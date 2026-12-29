"""Check the packaged ResourceManager stdio MCP tool catalog without a GUI."""

import json
import os
import queue
import subprocess
import sys
import threading


def main() -> None:
    executable = sys.argv[1]
    environment = os.environ.copy()
    if len(sys.argv) > 3:
        environment["RESOURCEMANAGER_CLIENT_PID"] = sys.argv[3]
    process = subprocess.Popen(
        [executable, "--mcp"],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL,
        text=True,
        encoding="utf-8",
        env=environment,
    )
    responses: queue.Queue[dict] = queue.Queue()

    def read() -> None:
        assert process.stdout is not None
        for line in process.stdout:
            responses.put(json.loads(line))

    threading.Thread(target=read, daemon=True).start()

    def request(message: dict) -> None:
        assert process.stdin is not None
        process.stdin.write(json.dumps(message, separators=(",", ":")) + "\n")
        process.stdin.flush()

    try:
        request({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-03-26", "capabilities": {},
            "clientInfo": {"name": "mcp-smoke", "version": "1"}}})
        initialized = responses.get(timeout=10)
        assert initialized.get("id") == 1 and "result" in initialized, initialized
        assert "resource_manager_get_skill" in initialized["result"].get("instructions", "")
        request({"jsonrpc": "2.0", "method": "notifications/initialized"})
        request({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
        listed = responses.get(timeout=10)
        assert listed.get("id") == 2 and "result" in listed, listed
        tools = listed["result"]["tools"]
        names = {tool["name"] for tool in tools}
        assert len(names) == len(tools) == 173, f"expected 173 unique MCP tools, found {len(names)} of {len(tools)}"
        assert not any(name.startswith("resource_manager_admin_") for name in names)
        assert sum(name.startswith("resource_manager_library_") for name in names) == 26
        for action in ("delete", "restore", "list_trash", "purge", "unreference", "ignore_update"):
            assert "resource_manager_library_" + action in names
        schemas = {tool["name"].removeprefix("resource_manager_"): tool for tool in tools}
        assert {"list_websites", "check_website", "publish_website", "deploy_website",
                "update_website", "replace_website_package", "remove_website"} <= schemas.keys()
        assert {"list_memos", "save_memo", "delete_memo", "list_personal_reminders",
                "save_personal_reminder", "respond_personal_reminder", "delete_personal_reminder"} <= schemas.keys()
        assert {name for name in schemas if name.startswith("project_")} == {
            "project_list", "project_create", "project_organize", "project_request_access", "project_set_member", "project_archive",
            "project_attach", "project_clone", "project_unlink", "project_status", "project_commit",
            "project_fetch", "project_pull", "project_push", "project_history"}
        for name in ("project_list", "project_history", "project_status"):
            assert schemas[name]["annotations"]["readOnlyHint"]
        for name in ("project_commit", "project_push", "project_pull"):
            assert {"serverId", "projectId", "path", "expectedHead", "expectedBranch"} <= set(schemas[name]["inputSchema"]["required"])
        assert {"serverId", "projectId", "scope"} <= set(schemas["project_organize"]["inputSchema"]["required"])
        assert "directory" in schemas["project_list"]["inputSchema"]["properties"]
        assert {"files", "message"} <= set(schemas["project_commit"]["inputSchema"]["required"])
        assert {"deviceId", "revision", "role"} <= set(schemas["project_set_member"]["inputSchema"]["required"])
        assert "mine" in schemas["library_search"]["inputSchema"]["properties"]
        assert schemas["get_skill"]["annotations"]["readOnlyHint"]
        revision_writes = ("remove_website", "replace_website_package", "delete_memo", "delete_personal_reminder",
                           "project_archive", "project_set_member")
        for name in revision_writes:
            assert "revision" in schemas[name]["inputSchema"]["required"]
        for name in (*revision_writes, "project_organize", "project_push", "project_pull", "project_unlink"):
            assert schemas[name]["annotations"].get("destructiveHint", True)
        assert "resource_manager_replace_publication_reference" in names
        for name in ("request_ai_search", "get_ai_request", "continue_ai_request", "send_ai_result", "cancel_ai_request", "list_ai_requests"):
            assert "resource_manager_" + name in names
        for name in ("resource_manager_download_resource",
                     "resource_manager_send_private_resource",
                     "resource_manager_upload_to_server",
                     "resource_manager_check_updates"):
            assert name in names, name
        print(f"PASS: MCP stdio advertised {len(names)} unique tools")
        if len(sys.argv) > 2:
            request({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {
                "name": "resource_manager_status", "arguments": {}}})
            called = responses.get(timeout=20)
            assert called.get("id") == 3 and "result" in called, called
            status = json.loads(called["result"]["content"][0]["text"])
            assert status["version"] == sys.argv[2], status
            print(f"PASS: MCP status reached running client version {status['version']}")
            request({"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {
                "name": "resource_manager_list_ai_requests", "arguments": {}}})
            called = responses.get(timeout=20)
            assert called.get("id") == 4 and "result" in called, called
            local_requests = json.loads(called["result"]["content"][0]["text"])
            assert isinstance(local_requests.get("requests"), list), local_requests
            print("PASS: MCP AI request listing reached the running client")
            request({"jsonrpc": "2.0", "id": 5, "method": "tools/call", "params": {
                "name": "resource_manager_get_capabilities", "arguments": {}}})
            called = responses.get(timeout=20)
            assert called.get("id") == 5 and not called["result"].get("isError"), called
            catalog = json.loads(called["result"]["content"][0]["text"])
            assert catalog["clientOnly"] and not catalog["serverAdmin"]
            assert catalog["version"] == sys.argv[2] and catalog["toolCount"] == len(names)
            assert {tool["name"] for tool in catalog["tools"]} == names
            print("PASS: client help and stdio expose the same client-only catalog")
            request({"jsonrpc": "2.0", "id": 6, "method": "tools/call", "params": {
                "name": "resource_manager_get_capabilities", "arguments": {"query": "删除资源"}}})
            called = responses.get(timeout=20)
            assert called.get("id") == 6 and not called["result"].get("isError"), called
            hits = json.loads(called["result"]["content"][0]["text"])["tools"]
            assert hits and hits[0]["name"] == "resource_manager_library_delete", hits
            print("PASS: Chinese resource deletion lookup finds the recoverable action first")
            for request_id, skill in enumerate(("resource-manager", "resource-library"), 7):
                request({"jsonrpc": "2.0", "id": request_id, "method": "tools/call", "params": {
                    "name": "resource_manager_get_skill", "arguments": {"name": skill}}})
                called = responses.get(timeout=20)
                assert called.get("id") == request_id and not called["result"].get("isError")
                template = json.loads(called["result"]["content"][0]["text"])
                assert template["version"] == sys.argv[2] and template["name"] == skill
                assert f"name: {skill}" in template["content"] and len(template["sha256"]) == 64
                print(f"PASS: current embedded {skill} is accessible over MCP")
    finally:
        if process.stdin:
            process.stdin.close()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.terminate()
            process.wait(timeout=5)


if __name__ == "__main__":
    main()
