---
applyTo: "**/*Tests.cs,**/*Test.cs,**/*.Tests/**/*.cs,**/tests/**/*.cs,**/test/**/*.cs"
---
# Test instructions

Adapted from MudXtra/dotnet-ai-setup `b93adc6d45c66ffa31772e8c458e9a0d7f5cf0cf`. See `docs/licenses/dotnet-ai-setup-NOTICE.md`. That notice does not license the rest of this repository.

Use these rules for test work. Keep tests small, deterministic, and behavior-focused. This repository uses xUnit `Assert` and bUnit. Do not add AwesomeAssertions or another assertion library.

## Do

* default to xUnit for test execution
* default to bUnit for Blazor component and Razor page tests
* keep tests in the test project that already owns the behavior (`PROJECTS.md`)
* use bUnit when testing rendered markup, parameters, cascading values, user interaction, validation messages, event callbacks, or conditional UI
* use plain unit tests when logic can be tested without rendering a component
* prefer the simplest test type that verifies the behavior
* test observable behavior through rendered output and callbacks, not component internals
* re-query DOM elements after interactions
* use `InvokeAsync()` for parameter changes and component method calls
* prefer async bUnit interactions such as `ClickAsync`, `ChangeAsync`, `BlurAsync`, and `InputAsync`
* register only the minimal required services in the test context
* mock or fake JavaScript interop, navigation, time, and external services as needed
* prefer targeted assertions on text, attributes, enabled or disabled state, validation messages, CSS classes, and callback results
* default to TDD when behavior changes
* keep tests isolated and deterministic
* prefer `TimeProvider` or a fake time provider; avoid `Task.Delay`
* ensure test names clearly describe the behavior being verified
* use local synthetic fixtures only; do not call Home Assistant, a camera, or a siren

## Don't

* do not create a separate Razor test project unless repository structure requires it
* do not use broad snapshot assertions when targeted assertions are enough
* do not test third-party library internals directly
* do not use unapproved libraries
* do not use live network calls, real external services, or unnecessary filesystem access
* do not put secrets or real identifiers in fixtures or sample inputs
* do not end test names with `Test` or `Async`
* do not include `Test_` in test names
* do not end test names with `_`
* do not weaken, skip, or delete a valid assertion to make a run pass

## Regression testing

* For each behavior bug fix, write a failing test first that captures the defect scenario and expected behavior.
* Keep at least one targeted assertion tied to the historical bug symptom.
* Preserve nearby existing behavior checks.
* Avoid broad refactors.

## Verification

Use `PROJECTS.md` for project-specific verification paths and commands.
