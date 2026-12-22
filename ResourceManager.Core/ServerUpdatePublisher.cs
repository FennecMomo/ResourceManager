using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace ResourceManager.Core;

internal sealed record SharedServerUpdate(string DeviceId, string ResourceId, long Size, ServerUpdateArchive.Proof Proof);

// The updater is not a chat peer. This route never grants access to a general catalog or a private group.
internal sealed class ServerUpdatePublisher(NodeStore store, ResourceCatalog catalog)
{
    internal const string Endpoint = "/api/v1/updates/server";

    private static bool IsPackageName(string name) =>
        name.StartsWith("ResourceManager.Server-", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase);

    private bool Published(LocalResource resource) =>
        resource.Kind == ResourceKind.File && IsPackageName(resource.Name) &&
        store.CanAccessGroup(resource.GroupId, null);

    private FileStream? Open(LocalResource resource, out ServerUpdateArchive.Proof proof, out Version version)
    {
        proof = null!;
        version = null!;
        FileStream? stream = null;
        try
        {
            if (!Published(resource)) return null;
            var file = catalog.ResolveFile(resource.Id, null);
            if (!file.Exists || file.Length is <= 0 or > ServerUpdateArchive.Limit) return null;
            stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > ServerUpdateArchive.Limit) return null;
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                version = Version.Parse(ServerUpdateArchive.Inspect(zip, out proof).Version);
            // A publication may be moved, replaced or revoked while the ZIP is being inspected.
            if (store.GetResource(resource.Id) == resource && Published(resource))
            {
                stream.Position = 0;
                var verified = stream;
                stream = null;
                return verified;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or
                                   InvalidDataException or CryptographicException or JsonException or NotSupportedException)
        {
            // Skip unavailable files, portable packages and invalid signatures without hiding other candidates.
        }
        finally { stream?.Dispose(); }
        return null;
    }

    internal IResult Serve(HttpContext context, string? id)
    {
        if (!WorkspaceProtocol.IsLanOrLoopback(context.Connection.RemoteIpAddress) ||
            !WorkspaceProtocol.IsLanOrLoopback(context.Connection.LocalIpAddress)) return Results.StatusCode(403);
        context.Response.Headers.CacheControl = "no-store";
        if (id != null)
        {
            if (!Guid.TryParseExact(id, "N", out _) || store.GetResource(id) is not { } resource ||
                Open(resource, out _, out _) is not { } stream) return Results.NotFound();
            return Results.Stream(stream, "application/zip");
        }

        SharedServerUpdate? latest = null;
        Version? best = null;
        foreach (var resource in store.GetResources())
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            using var stream = Open(resource, out var proof, out var version);
            if (stream == null || version <= best) continue;
            best = version;
            latest = new(store.GetSettings().Profile.DeviceId, resource.Id, stream.Length, proof);
        }
        return latest == null ? Results.NoContent() : Results.Ok(latest);
    }
}
