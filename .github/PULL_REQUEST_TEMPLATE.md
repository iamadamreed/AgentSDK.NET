## Summary

<!-- Describe what changed and why. -->

## Verification Checklist

- [ ] Builds cleanly with **0 warnings and 0 errors** on both `net10.0` and `net11.0` (`dotnet build AgentSDK.slnx -c Release`)
- [ ] All test suites pass (`dotnet test --solution AgentSDK.slnx -c Release --no-build`)
- [ ] `AgentSdk.Architecture.Tests` passes (Rings 0–1 remain free of `NATS.*`, `Google.Protobuf`, `Microsoft.Extensions.AI.*`, and sibling concrete driver deps)
- [ ] `PublicAPI.Unshipped.txt` updated for any intentional public API additions or changes
- [ ] `dotnet format whitespace AgentSDK.slnx --verify-no-changes --no-restore` passes
- [ ] `./scripts/verify-oss-hygiene.sh` and `python3 eng/scripts/verify-skills-lock.py` pass (zero internal, personal, or workstation path references)
- [ ] No `#pragma warning disable IL*` or `[UnconditionalSuppressMessage]` added for AOT/trim warnings
