"""Read-only MCP transport check. Usage: python smoke_mcp.py <VppDriver.exe>"""
import json
import subprocess
import sys
from pathlib import Path

exe = Path(sys.argv[1]).resolve(strict=True)
requests = [
    {"jsonrpc": "2.0", "id": "discover-probe", "method": "server/discover"},
    {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2024-11-05", "capabilities": {},
        "clientInfo": {"name": "kiro-integration-smoke", "version": "1"}}},
    {"jsonrpc": "2.0", "method": "notifications/initialized"},
    {"jsonrpc": "2.0", "id": 2, "method": "tools/list"},
    {"jsonrpc": "2.0", "id": 3, "method": "ping"},
    {"jsonrpc": "2.0", "id": "中文-UTF8", "method": "ping"},
]
result = subprocess.run([str(exe)], input="\n".join(json.dumps(r, ensure_ascii=False) for r in requests) + "\n",
                        capture_output=True, encoding="utf-8", timeout=30)
assert result.returncode == 0, "Driver exited unsuccessfully"
responses = [json.loads(line) for line in result.stdout.splitlines() if line.strip()]
assert responses[0]["id"] == "discover-probe" and responses[0]["error"]["code"] == -32601
responses = responses[1:]
assert [r["id"] for r in responses] == [1, 2, 3, "中文-UTF8"], "Notification or UTF-8 round trip failed"
assert responses[0]["result"]["protocolVersion"] == "2024-11-05"
tools = responses[1]["result"]["tools"]
assert len(tools) == 17 and any(t["name"] == "vpp_load_file" for t in tools)
assert responses[2]["result"] == {}
print("PASS: discovery fallback, initialize, notification, 17 tools, ping, UTF-8 round trip; stdout is JSONL only")
