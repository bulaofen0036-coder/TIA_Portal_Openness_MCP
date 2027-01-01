# Optional plc-fence check before imports

[plc-fence](https://github.com/RGFard/plc-fence) is a small local service that holds one rules file and an
approval page. With this option on, `ImportBlocksFromDocuments` asks it before any block is changed:
the rules answer allow, block or ask, and "ask" waits for a person to press Approve.

It is **off by default**. When it is off, nothing changes: no fence service, no network call, no file hashing.

This first version covers `ImportBlocksFromDocuments` only. Compile, download and the inline-source tools
are not checked yet.

## Turn it on

1. Start plc-fence on the same computer (its approval page runs on `http://127.0.0.1:8765`).
2. Start the MCP server with `--plc-fence`, or set `TIA_MCP_PLC_FENCE=1`.
3. Point it to the fence's check token:

| Setting | Default | Meaning |
|---|---|---|
| `TIA_MCP_PLC_FENCE_TOKEN_FILE` | (required) | Path to plc-fence's `.fence_secrets/check_token`. The token is read per import and never logged. |
| `TIA_MCP_PLC_FENCE_URL` | `http://127.0.0.1:8765` | Must be a loopback address (127.0.0.1, ::1, localhost). |
| `TIA_MCP_PLC_FENCE_MAX_WAIT_SECONDS` | `900` | Longest wait for a person (1 to 3600). The fence's own expiry also ends the wait. |

In plc-fence, the PLC must be listed as a test target (`program_changes.test_targets`, key `project/cpu`),
otherwise every import to it is blocked.

The flag covers the MCP server only. The `tia` CLI verbs refuse to run with `--plc-fence`.

## What happens on an import

1. The existing checks run first, as before (read-only mode, version check, the tool's own checks).
2. The server reads the target (project, PLC, block group) and hashes the files the import will read:
   each matching `.s7dcl` and its `.s7res` (`Name.s7res`, `Name.*.s7res`).
3. It sends `POST /check` with `operation: import`, the target, the block names, the files with SHA-256,
   `safety_blocks: "unknown"` (the documents are not parsed) and `live_download: false`.
4. `allow`: go to step 6. `block`: stop. `ask`: wait for the person (`GET /check/{id}?wait=25`).
   While it waits, it gives back the shared TIA operation lock, so other clients can still read the project.
   The approval URL is logged and sent as a progress message.
5. After approval, with the lock held again, it reads the target and hashes the files again. A different
   project, PLC or group, or any file added, removed or edited, stops the import.
6. For an approval, it spends it with `POST /check/{id}/use` (single use, same hashes), then imports.

## When it stops

Any answer that is not a clear yes stops the import **before any block is changed**: block, denied,
expired, a changed target or file, no answer in time, the fence not reachable, a non-200 answer, an unknown
API version or JSON it can't read. The tool then returns `success: false` and the message
`Stopped by plc-fence: <reason> Nothing was imported.`, with details in `meta.plcFence`.

## Tests

`tests/TiaMcpServer.Tests/PlcFenceTests.cs` runs offline against a mock fence: the disabled path, allow,
an approved import, and every stop case above, including changed inputs and a timeout. For each stop case it
checks that the import callback was never invoked.
