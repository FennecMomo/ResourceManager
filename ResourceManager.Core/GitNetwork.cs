using System.Diagnostics;
using System.Text;

namespace ResourceManager.Core;

public sealed partial class WorkspaceClient
{
    internal async Task<GitConnection> GitConnectionAsync(ServerBinding b, WorkspaceSession s, string id, CancellationToken ct)
    {
        var grant = await GetProjectGrantAsync(b, s, id, ct).ConfigureAwait(false);
        return new(GitProject.Remote(b, id), store.GetSettings().Profile.DeviceId, grant.Password);
    }
}

// All settings are process-local. A saved remote contains only the clean project URL.
internal sealed class GitConnection(string url, string device, string password)
{
    public string Url => url;
    private readonly string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(device + ":" + password));

    public async Task<GitResult> RunAsync(string path, CancellationToken ct, params string[] args)
    {
        var start = GitTools.Command(path, args);
        Configure(start);
        var result = await GitTools.RunAsync(start, ct).ConfigureAwait(false);
        string Scrub(string text) => text.Replace(basic, "***").Replace(password, "***");
        return new(result.ExitCode, Scrub(result.Output), Scrub(result.Error));
    }

    private void Configure(ProcessStartInfo start)
    {
        var count = 0;
        void Add(string key, string value)
        {
            start.Environment[$"GIT_CONFIG_KEY_{count}"] = key;
            start.Environment[$"GIT_CONFIG_VALUE_{count++}"] = value;
        }
        // Do not follow redirects or run repository hooks with the temporary credential.
        Add("protocol.allow", "never");
        Add("protocol.http.allow", "always");
        Add("protocol.https.allow", "always");
        Add("credential.helper", "");
        Add("http.followRedirects", "false");
        Add("http.proxy", "");
        Add("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
        Add($"http.{url}.extraHeader", "Authorization: Basic " + basic);
        Add("filter.lfs.process", "git-lfs filter-process");
        Add("filter.lfs.required", "true");
        Add("lfs.url", url + "/info/lfs");
        Add("lfs.pushurl", url + "/info/lfs");
        Add("lfs.locksverify", "false");
        Add("lfs.transfer.maxretries", "2");
        Add("lfs.basictransfersonly", "true");
        start.Environment["GIT_CONFIG_COUNT"] = count.ToString();
        start.Environment["NO_PROXY"] = new Uri(url).Host;
        start.Environment["no_proxy"] = new Uri(url).Host;
    }
}
