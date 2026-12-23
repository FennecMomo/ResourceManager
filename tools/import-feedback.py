"""Preview or merge selected attachment-free feedback from a local server.db."""
import argparse
import http.client
import ipaddress
import json
from pathlib import Path
import re
import sqlite3
import sys
from urllib.parse import urlsplit


def selected_issues(source, selection):
    ids = [line.strip() for line in selection.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    if not 1 <= len(ids) <= 200 or len(set(ids)) != len(ids) or any(not re.fullmatch("[0-9a-f]{32}", i) for i in ids):
        raise ValueError("清单须包含 1 至 200 个不同的反馈编号，每行一个 32 位小写编号。")
    db = sqlite3.connect(source.resolve(strict=True).as_uri() + "?mode=ro", uri=True)
    db.row_factory = sqlite3.Row
    try:
        db.execute("PRAGMA query_only=ON")
        db.execute("BEGIN")
        origin = db.execute("SELECT value FROM settings WHERE key='server_id'").fetchone()
        if not origin or db.execute("PRAGMA quick_check").fetchone()[0] != "ok":
            raise ValueError("来源数据库缺少服务器编号或检查失败。")
        issues = []
        for issue_id in ids:
            row = db.execute("SELECT * FROM issues WHERE id=?", (issue_id,)).fetchone()
            if not row:
                raise ValueError(f"反馈 {issue_id} 不在源数据库中。")
            if db.execute("SELECT 1 FROM attachments WHERE issue_id=? LIMIT 1", (issue_id,)).fetchone():
                raise ValueError(f"反馈 {issue_id} 含附件。请先将该反馈从清单中移出。")
            issues.append({
                "id": row["id"], "clientId": row["client_id"], "submissionId": row["submission_id"],
                "nickname": row["nickname"], "category": row["category"], "title": row["title"],
                "body": row["body"], "userName": row["user_name"], "appVersion": row["app_version"],
                "osDescription": row["os_description"], "osArchitecture": row["os_architecture"],
                "processArchitecture": row["process_architecture"], "status": row["status"],
                "rejectionReason": row["rejection_reason"] if "rejection_reason" in row.keys() else None,
                "createdUtc": row["created_utc"], "updatedUtc": row["updated_utc"], "attachments": []
            })
        return origin[0], issues
    finally:
        db.close()


def transfer(args):
    origin, issues = selected_issues(args.source, args.ids)
    target = urlsplit(args.admin)
    if (target.scheme != "http" or target.username is not None or target.password is not None
            or target.path not in ("", "/") or target.query or target.fragment or not target.port):
        raise ValueError("请填写本机或局域网管理地址，带端口且不含路径。")
    address = ipaddress.ip_address(target.hostname)
    if not address.is_loopback and not any(address in ipaddress.ip_network(net) for net in (
            "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7")):
        raise ValueError("只支持直接连接本机或局域网管理端口。")
    # No proxy, redirect or transfer of the source database, signing key or client settings.
    conn = http.client.HTTPConnection(str(address), target.port, timeout=30)

    def request(method, route, payload=None):
        headers = {"Content-Type": "application/json", "X-ResourceManager-Import": "1"}
        conn.request(method, "/admin/api/" + route, payload, headers)
        response = conn.getresponse()
        body = response.read(65536)
        if response.status != 200:
            raise ValueError(f"HTTP {response.status} {body.decode('utf-8', 'replace')[:240]}")
        return json.loads(body)

    try:
        server = request("GET", "state")["server"]
        if server["serverId"] != args.target_id or server["serverId"] == origin:
            raise ValueError("目标服务器身份不匹配或与来源相同，未发送记录。")
        batch = {"sourceServerId": origin, "targetServerId": args.target_id, "issues": issues, "apply": args.apply}
        body = json.dumps(batch, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        if len(body) > 2 * 1024 * 1024:
            raise ValueError("单批数据超过 2 MiB，请分批导入。")
        return request("POST", "issues/import", body)
    finally:
        conn.close()


def main():
    parser = argparse.ArgumentParser(description="按清单迁移无附件的历史反馈，默认只预览。")
    parser.add_argument("--source", type=Path, required=True, help="来源 server.db 路径")
    parser.add_argument("--ids", type=Path, required=True, help="选定的反馈编号清单，每行一个")
    parser.add_argument("--admin", required=True, help="目标服务端管理地址，包含 http:// 和端口")
    parser.add_argument("--target-id", required=True, help="目标服务器 ID")
    parser.add_argument("--apply", action="store_true", help="备份并提交，省略时只预览")
    try:
        result = transfer(parser.parse_args())
    except (sqlite3.Error, OSError, http.client.HTTPException, ValueError, KeyError, IndexError) as error:
        sys.exit(f"导入未确认，请先重新预览。{error}")
    print(json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
