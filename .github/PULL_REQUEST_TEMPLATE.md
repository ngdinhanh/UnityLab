## Summary
Describe what this PR changes and why.

## Checklist
- [ ] `cargo test --manifest-path tools/native/Cargo.toml` passes
- [ ] `dotnet test tools/hotpatch.tests/HotPatch.Tests.csproj -c Release` passes
- [ ] `npm test` (`node tools/tests/test-fast.mjs`) passes
- [ ] If CLI help or MCP schemas changed, regenerated `tools/native/help_catalog.json` / `tools/native/mcp_catalog.json`
- [ ] No private paths, secrets, or compiled binaries committed
