# DevRpc.Cli — `devrpc`

Agent side of DevRpc: an MCP server for AI agents and a CLI for humans.

```
dotnet tool install -g DevRpc.Cli
devrpc login --url https://my-devrpc.azurewebsites.net --key <agent key>
claude mcp add devrpc -- devrpc mcp
```

MCP tools: `list_targets`, `describe_target`, `invoke_method`, `get_value`, `set_value`, `watch`, `read_logs`
(real-time with `wait_seconds`), `clear_logs`, `configure_capture`, `process_info`, `app_control`, `deploy_patch`
(diff upload of a local build folder), `rollback`, `list_deployments`, `run_command`, `list_files`, `read_file`.

CLI: `devrpc targets | describe | logs -f | call | get | set | watch | app | deploy | rollback | deployments | sh | info | keygen`.

Configuration: `--url/--key`, `DEVRPC_URL`/`DEVRPC_API_KEY`, or `~/.devrpc/config.json` (written by `devrpc login`).
