# AI_REVIEW.md - Pull request and general code change review checklist

Adapted from MudXtra/dotnet-ai-setup `b93adc6d45c66ffa31772e8c458e9a0d7f5cf0cf`. The template license notice in `docs/licenses/dotnet-ai-setup-NOTICE.md` applies to the copied template text only and does not license the rest of this repository.

Use this checklist before proposing or accepting code changes. Unless target repository guidance explicitly varies, use these baseline rules.

## Scope

* confirm the change stays within the requested task
* confirm the change is the smallest possible change to solve the problem
* confirm no unrelated refactors or file moves were introduced
* confirm vendored files and third-party notices were not modified unless the task asked for a provenance update
* confirm AI tooling changes and feature changes are kept separate when both are requested

## Architecture and dependencies

* confirm logic is placed in the correct project and fits existing patterns
* confirm dependency direction remains appropriate
* confirm no unapproved dependencies were introduced; prefer dependencies that are free and open source when they exist

## Security and data handling

* confirm no secrets, tokens, passwords, certificates, private URLs, or real connection strings were added
* confirm sensitive data is not logged, exposed, or copied into examples or tests
* confirm the client still cannot receive Home Assistant tokens, camera credentials, stream URLs, or siren endpoints
* confirm Ingress remains the only door and alarm mutation remains administrator-only
* confirm demo and test fixtures stay synthetic and do not call a real Home Assistant, camera, or siren
* confirm configuration changes are safe for local, CI, and production use

## Component and UI rules

* confirm component parameters are auto-properties only and never set through `@ref`
* confirm existing component, UI, and application patterns are preserved unless a change is required
* confirm accessibility remains intact, including keyboard support and ARIA expectations
* confirm UI text stays readable, wraps without clipping, and does not truncate critical information

## Testing

* confirm a focused test was added or updated when behavior changed
* confirm tests can actually fail
* confirm tests follow this repository's xUnit and bUnit conventions and do not add unapproved libraries
* confirm tests avoid cached element references across interactions and use async interaction helpers where applicable
* confirm tests avoid unnecessary delays or brittle timing
* confirm test failures are resolved by fixing root causes, never by weakening, skipping, or deleting valid assertions

## Code quality

* confirm the diff is minimal, readable, and free of warning suppressions
* confirm XML `<summary>` docs exist for new public APIs

## Verification

* confirm the exact commit SHA being reviewed is recorded
* confirm the review never claims a test, build, or check that was not actually executed
* confirm suggested code changes are tested against the reproduction before proposing; if an edge case prevents local execution, state plainly that the suggestion is unverified

## Output expectations

* keep feedback brief and actionable
* separate required fixes from optional suggestions
* suggest concrete code fixes when possible
* provide exact verification commands for any suggested changes
* do not request unnecessary cleanup outside task scope

## Verification commands

```bash
dotnet build <project.csproj> --nologo
dotnet test <test-project.csproj> --filter "FullyQualifiedName~<TestName>" --nologo
dotnet test <test-project.csproj> --no-build --nologo --blame-hang --blame-hang-timeout 30s
dotnet format <project.csproj> --include <changed-files>
```
