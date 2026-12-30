# Foundatio Agent Guidelines

## Commands

```bash
dotnet build Foundatio.slnx
dotnet test --solution Foundatio.slnx
dotnet test --project tests/Foundatio.Tests/Foundatio.Tests.csproj --filter-method "*TestName*"
dotnet format Foundatio.slnx
```

Use `Foundatio.All.slnx` in a multi-repo workspace.

## Coding

- Follow `.editorconfig` and `dotnet format` (build enforces `IDE1006`, `IDE2003`, `CA2254`, file-scoped namespaces, unused usings).
- Brace multiline conditions/bodies and every branch of mixed `if`/`else if`/`else` chains.
- Keep one type per file (`partial` for source generators only). Use `while (true)` only for documented CAS retry loops.
- Log messages: no trailing period; join clauses with commas. Let exceptions propagate unless handled; don't log merely to rethrow.
- Reserve "publish" for `IMessageBus`; use "store", "swap", or "replace" for in-memory state.
- Use `.AnyContext()` in `src/`, never tests. Leave vendored `FastCloner`/`Nito.*` untouched; avoid `!` forwarding nullable params.
- Validate with `ArgumentException.ThrowIfNullOrEmpty` / `ArgumentNullException.ThrowIfNull`; use feature exceptions (`CacheException`, `StorageException`, `MessageBusException`, `QueueException`, `LockException`).

## Testing

- Inherit `TestWithLoggingBase` (or feature harness base), take `ITestOutputHelper`, use `Log` and `TestCancellationToken`.
- Use `// Arrange`/`// Act`/`// Assert` (combined when inseparable), insert tests alphabetically, put helpers at bottom.
- Build clients via one factory (`Log`, serializer, resilience); use `FakeTimeProvider` over real delays.
- Preserve existing assertions; only add tests pinning real behavior or bug fixes.

## Before Finishing

- Public API/behavior changes: update XML docs, `docs/`, and `.agents/skills/foundatio/SKILL.md`.
- Shared abstractions, base classes (`QueueBase`, `MessageBusBase`, `HybridCacheClient`, `CacheLockProvider`), `Foundatio.TestHarness`, or provider docs: use `.agents/skills/cross-repo-validation/SKILL.md` (local only unless publish requested).
