# Agent Mail regression probes

These offline probes preserve focused checks for Agent Mail behavior that is easy to regress:

- `QueryParserProbe.cs`: quoted search text, contact resolution, and Chinese/English query syntax.
- `AliasSenderProbe.cs`: sender-name precedence for root aliases, secondary aliases, and explicit alias names.
- `GmailProfileProbe.cs`: Gmail profile-address fallback after userinfo timeout, rejection, and failure.

Run them from the repository root with:

```powershell
pwsh -NoProfile -File .\scripts\development\windows\validation\run-agentmail-probes.ps1
```

The probes use synthetic addresses and tokens, make no network requests, and require the .NET 11 SDK pinned by `global.json`. A successful run prints `PASS` for each assertion and exits with code 0.
