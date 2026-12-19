# Agent Mail regression probes

These offline probes preserve focused checks for Agent Mail behavior that is easy to regress:

- `QueryParserProbe.cs`: quoted search text, contact resolution, and Chinese/English query syntax.
- `AliasSenderProbe.cs`: sender-name precedence for root aliases, secondary aliases, and explicit alias names.
- `GmailProfileProbe.cs`: Gmail profile-address fallback after userinfo timeout, rejection, and failure.
- `ArchiveProbe`: attachment preview, filename sanitization, deduplication, collision safety, and stale-plan rejection.
- `AutomationProbe`: rule matching, persistence, opt-in execution, concurrent deduplication, history limits, and deterministic classification.

Run them from the repository root with:

```powershell
pwsh -NoProfile -File .\scripts\development\windows\validation\run-agentmail-probes.ps1
```

The probes use synthetic addresses, tokens, and mail fixtures; make no network requests; and never read account data. They require the .NET 11 SDK pinned by `global.json` and Python 3 for the archive fixture generator. A successful run prints `PASS` for each assertion and exits with code 0.
