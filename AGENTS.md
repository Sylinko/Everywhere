# Everywhere Agent Guidelines

This file contains repository-wide rules. Keep it short enough to read before every task.
Topic-specific guidance lives under `docs/References` and must be read only when the task touches the corresponding area.

## Code of Conduct
- Never modify the code unless explicitly instructed to do so-for example, with a command such as "Start implementation". But you can still execute commands, write temporary probe code, or use other methods to gather information.
- During implementation, if any deviations from the plan occur, need a temporary workaround, or face other unexpected situations, depending on the severity of the issue, either record it in `temp.md` or pause and discuss it with the user.

## Required References

- For Avalonia controls, Views, Presentation objects, DynamicData-backed UI collections, virtualization, or UI animation, read [`docs/References/AvaloniaViewPresentation.md`](docs/References/AvaloniaViewPresentation.md) before making changes.

## Source of Truth and Change Discipline

- Inspect the current implementation and its call sites before changing it. Design documents may lag behind the code after later refactoring and are not automatically authoritative.
- Discuss new NuGet packages or other dependencies with the user before introducing them, especially when the existing code can implement the requirement at a reasonable cost.
- Remove obsolete compatibility layers when they have no real callers and are not required by a public API, serialized format, or other compatibility boundary.
- State your assumptions explicitly. If anything is unclear or has multiple interpretations, stop, describe the ambiguity, and ask before proceeding.
- If a simpler approach exists, say so. Push back when warranted.

## C# Style and Type Layout

- Follow formatting rules in the applicable `.editorconfig`; inspect relevant sections rather than unrelated settings. Use nearby code for choices the configuration does not specify, and do not mechanically compact or expand code.
- Follow standard .NET naming conventions, including .NET capitalization of acronyms.
- Keep APIs open for future extensibility: prefer `public` when no concrete ownership, lifetime, or safety boundary requires `internal` or `private` visibility.
- Use `var` for all local variable declarations.
- Prefer ZLinq (`AsValueEnumerable()`) for synchronous in-memory query chains, especially over arrays and lists. Use a direct loop for simple traversal or to combine several passes. Keep provider queries and async streams on their native APIs.
- Do not assume a single LINQ operator gets faster with ZLinq. For performance-sensitive changes, compare the actual source type and overload, and distinguish allocation savings from elapsed time.
- Give Boolean properties, fields, parameters, and local variables a clear semantic prefix such as `Is`, `Has`, `Can`, or `Should`; private fields retain the underscore prefix, for example `_isDisposed` and `_hasCount`. Preserve established framework or API contract names whose Boolean semantics are already unambiguous, such as `Dispose(bool disposing)`.
- Use expression-bodied members only when the complete declaration and expression fit readably on one line. If either the signature or expression spans multiple lines, use a block body. Prefer expression bodies for simple single-line properties. This rule does not apply to lambdas.
- Prefer guard clauses and early returns over unnecessary nesting. This concerns control flow, not whether braces or line breaks should be omitted.
- Keep simple declarations, invocations, and expressions on one line when readable. This preference does not extend to documentation or control-flow blocks. Follow configured brace rules and preserve clear visual grouping.
- Within a type, normally order member categories as follows:
  1. properties;
  2. events;
  3. fields;
  4. methods.
- Static or readonly members may be placed earlier within their category when that improves readability. Do not mechanically reorder existing code solely to enforce this preference.
- Non-constant fields must be `private`. Constants may use the visibility appropriate to their API, including `public` or `internal`.
- Public nested types may appear at the beginning or end of their containing type. Place private nested types at the end.
- Do not retain unused positional-record parameters. They become captured state and implicitly participate in generated equality, hashing, and string formatting.
- Never use `_ = DoAsync()` fire-and-forget pattern. Use `TaskExtensions.Detach` instead.
- Avoid using `!` to suppress null warnings whenever possible. Best practices: Mark `out` parameters with the `NotNullWhenAttribute`; mark initialization methods with the `MemberNotNullAttribute`; use `if` statements to check for potential null fields in advance.
- `#region` is allowed when it genuinely improves navigation; it is not a substitute for a well-factored type. `partial class` is preferred for large types that genuinely need to be split across files.

## Architecture and Production APIs

- Optimize for the application's real ownership, call paths, and lifetime. Do not design internal APIs as generic libraries for hypothetical consumers.
- Match runtime argument validation to a real boundary. Within trusted, nullable-enabled solution code, rely on the type system and nullable analysis instead of repeating null or argument checks by default. Validate data that crosses external, serialization, reflection, plugin, native, or other boundaries where compile-time contracts do not apply.
- Prefer fewer states, objects, synchronization mechanisms, and intermediate abstractions, but never at the cost of stable identity, incremental updates, correct lifetime, or readability. Judge simplicity by ownership and behavior, not line count.
- Constructors must express a clear production purpose. Avoid ambiguous default parameters and forwarding-only constructor chains.
- Preserve source and binary compatibility for public and protected APIs used by mods. Adding even an optional parameter changes the CLR signature, so retain the original overload. Verify affected calls with a previously compiled mod package, not just a rebuild against the new host.

## Comments and Documentation

- Write all code comments and XML documentation comments in English.
- Prefer multiline XML `<summary>` comments.
- Add necessary XML documentation to public APIs. Use `<inheritdoc />` for interface implementations and overrides when the inherited contract is sufficient.
- Preserve useful existing comments during refactoring. Do not remove documentation merely because the surrounding implementation is being rewritten.
- Document non-obvious lifetime rules, thread boundaries, state transitions, algorithms, and performance tradeoffs in enough detail for a future maintainer to understand why the design exists.
- Write technical specifications in English under an appropriate subdirectory of `docs`.

## Localization

- Everywhere uses source-generated localization APIs. Use those APIs instead of manually maintained resource accessors.
- For persistent UI text, carry `IDynamicLocaleKey` through result models and RPC contracts and subscribe through bindings (e.g. `{Binding MessageKey^}`). It supports MessagePack serialization; do not resolve it before presentation.
- Compose dynamic messages with `FormattedDynamicLocaleKey` and `AggregateDynamicLocaleKey`; use `DirectLocaleKey` for literal values such as paths. Avoid string interpolation or concatenation that discards localization structure.
- `LocaleKey.SomeKey.I18N()` resolves once. Use it for intentional language snapshots such as Toast and Dialog text, not persistent UI state.
- Logs and CLI stdout/stderr may remain English strings. Keep diagnostic text separate from localized UI messages; do not use CLI output as a structured UI message contract.
- Name localization keys after their current semantic meaning and owning area. Do not preserve an obsolete feature prefix after a value becomes shared.
- Prefix genuinely shared localization keys with `Common_`.

## Tests and Verification

- Retain tests only when they protect an agreed requirement or necessary contract, reproduce a bug from a real usage scenario, or serve another concrete, lasting need. Use comments to record non-obvious contract or bug context; explicitly justify the need for any other retained test.
- Treat tests as temporary when they serve only a one-off investigation or implementation check without lasting behavioral value, cover invented scenarios or failures unsupported by real usage or required contracts, or exercise speculative extensibility outside the agreed scope.
- Give every temporary test a prominent `// [TEMPORARY] ...` comment stating its purpose. Keep temporary tests and newly added helpers used exclusively by them out of staging and commits. List their locations at handoff so the user can remove them during pre-commit review.
- Name test methods in PascalCase, with underscores separating the scenario, action, and expected result. For example: `UpdateContent_WhenConditionBecomesFalse_ClearsChild`.
- Do not add production methods, constructors, properties, or other hooks solely to make tests easier. Tests should use normal production entry points, mocks, reflection, or `UnsafeAccessor` where appropriate. Reconsider tests that would materially distort the production design.
- Follow the repository's existing build and test practices and choose verification proportionate to the scope and risk of the change.
- After implementation, use Rider MCP to inspect changed files for errors, warnings, and relevant code-analysis findings, alongside the appropriate build and tests. If Rider is unavailable, report the missing inspection rather than treating it as passed.