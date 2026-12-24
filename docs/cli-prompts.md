# CLI prompts

Let a command-line tool ask you something **in the island** instead of in the
terminal. The tool posts the question, blocks, and gets your answer back the
moment you click.

```
OpenCode ──POST /ask──▶ tag island ──▶ you click ✓ or ✕ ──▶ {"action":"allow"} ──▶ OpenCode continues
```

## The tray toggle

Right-click the tray icon → **`CLI prompts: On`** / **`Off`** (green when on).
Turning it off immediately releases anything waiting with `unavailable`, so
callers fall back to their own terminal prompt.

## Calling it from a script: `tools/tagask.ps1`

```powershell
out = & tools\tagask.ps1 -Message "Run dotnet build?" -Title "Permission needed"
switch ($LASTEXITCODE) {
  0 { /* first action (Allow)  */ }
  1 { /* second action (Deny)  */ }
  2 { /* unavailable: tag isn't running or prompts are off — ask yourself */ }
  3 { /* timeout / cancelled */ }
}
```

| Parameter | Default | |
|---|---|---|
| `-Message` | *required* | the question, max 500 chars |
| `-Title` | `Permission needed` | headline |
| `-App` | `OpenCode` | name shown above the title |
| `-Actions` | `Allow`, `Deny` | up to 4 labels; first two become ✓ / ✕ |
| `-TimeoutSeconds` | `0` (use tag's setting) | 5–600 |
| `-NoWait` | off | queue it and return immediately (`queued`, exit 0) |

## Calling it from a model: the MCP server

`mcp/` is a dependency-free MCP server exposing one tool, `ask_user`.

```powershell
dotnet build mcp\TagMcp.csproj -c Release
```

```json
{
  "mcpServers": {
    "tag-island": {
      "command": "dotnet",
      "args": ["C:\\path\\to\\tagdynamic\\mcp\\bin\\Release\\net10.0\\tagmcp.dll"]
    }
  }
}
```

`ask_user(message, title?, actions?, timeout_s?)` blocks until you answer and
returns the chosen action as tool text (`allow`, `deny`, `timeout`, …). If the
island can't take the question it returns `isError: true` with an
`unavailable:` message, which is the signal to ask in the terminal instead.

## Wire format

`tag` publishes a per-launch endpoint file at:

```
%APPDATA%\tag\endpoint.json   →  {"pid":…,"port":…,"token":"…","version":"1.0.0"}
```

```
POST http://127.0.0.1:<port>/ask
Authorization: Bearer <token>
Content-Type: application/json

{"app":"OpenCode","title":"Permission needed","message":"Run dotnet build?",
 "actions":[{"id":"allow","label":"Allow"},{"id":"deny","label":"Deny"}],
 "timeoutMs":60000}

→ 200 {"action":"allow"}          (blocks until you click, time out, or cancel)
→ 200 {"queued":true}             (?wait=0 — fire and forget)
→ 409 {"action":"unavailable"}    prompts off, or the island is disabled
→ 403 {"error":"forbidden"}       missing/wrong token, or an Origin header
→ 429 {"error":"queue_full"}      more than 8 questions waiting
→ 429 {"error":"rate_limited"}    more than 20 questions a minute

GET /health → {"pid":…,"port":…,"version":"…"}   (no token needed)
```

## Behaviour on the island

- A prompt **always** shows, even when the island is idle or hidden — the
  caller is blocked, so hiding it would deadlock you.
- The 5 s auto-hide clock is suspended while an answer is pending, then
  restarts normally once you answer.
- Questions queue: one on screen at a time, up to 8 waiting.
- While a prompt is up, regular notifications are dropped (they share the
  same card and the caller matters more).

## Safety

- Listens on `127.0.0.1` only.
- Requires the per-launch random token, so a random web page can't prompt you.
  Requests carrying an `Origin` header are refused outright.
- Message capped at 500 chars, 4 actions max, 8 queued, 20 per minute.
- If `tag` exits with questions pending, they all complete as `cancelled`.
