# Kiro CLI integration

VppDriver is a client-independent MCP stdio server. VppEasyBuilder launches it
through the generated `vpp-copilot` Kiro agent. The stdout channel is UTF-8 JSONL;
diagnostics go to stderr. No Claude CLI installation is required.

Unknown JSON-RPC requests return `-32601 Method not found`; notifications receive
no reply. This lets modern Kiro clients probe `server/discover` and immediately
fall back to the driver's date-version `initialize` handshake. Returning
`result: null` here is invalid for Kiro's MCP result schema and caused a 30-second
startup timeout even though direct initialization worked.

Build `VppDriver/VppDriver.csproj` with MSBuild, `Configuration=Debug` and
`Platform=x64`. In the sibling `VppEasyBuilder` checkout, build with the same
configuration/platform: its build copies the driver and runtime DLLs from
`Cognex-VisionPro-AGI/VppDriver/bin/x64/Debug` into the app's `driver` directory.
Release builds use the corresponding Release directory.

The knowledge database `visionpro_all.db` and `license.key` remain local deployment
files next to the driver. They are not created, copied from other machines, or
committed by this integration. Existing driver activation is still required for
tool calls. Model selection and Kiro login belong to the frontend/CLI, not MCP.

Transport smoke test (does not modify VPP files or require model login):

```powershell
python VppDriver/smoke_mcp.py VppDriver/bin/x64/Debug/VppDriver.exe
```

For a deployed licensed driver, optionally pass a sample VPP as the second
argument. The test copies it to a temporary directory, loads the copy twice,
reads its root name, and verifies the process exits after stdin closes.
QuickBuild JobManager/Job roots are shut down on EOF and on replacement; otherwise
their internal threads can leave the MCP driver alive. Shutdown does not save or
modify the project.

The frontend creates `.kiro/agents/vpp-copilot.json` in its per-user workspace,
with `mcpServers.vpro-expert.command` set to the absolute driver path. The agent
exposes only read/search tools and this MCP server. See the sibling frontend's
`docs/kiro-integration.md` for setup and validation details.
