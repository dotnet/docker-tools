---
applyTo: "**/*.cs"
---

# C# guidance for ImageBuilder

## Code organization

Ensure each thing is computed in one place only.
This doesn't mean DRY or zero duplication - what it does mean is:

- Do not duplicate core business logic across multiple callers or modules.
  This is a sign of a poor abstraction.
  Push the logic down in the stack to make other layers impossible to get wrong.
- Allow duplication of methods, CLI commands, etc. that just incidentally happen to share similar structures.

## Coding style

- Never use the null-forgiving operator.
- Do not overly nest method and constructor calls.
- Keep complex expressions out of `for` and `foreach` declarations.
  Consider assigning collections to a local variable with a descriptive name instead.
- Do not use optional method parameters, because this encourages tacking on extra parameters to existing methods instead of re-thinking abstractions.
- Accept and pass `CancellationToken`s through all async methods.

## Naming

Parts of speech must be unambiguous:

- Method names must start with verbs.
- Type names must never read like verbs or actions.
- Booleans:
  - May use common prefixes: `is`, `has`, `are`, `can`, `allows`, `supports`
  - Must be affirmative (avoid double negatives).
- Plural type names are reserved for types that hold a collection.

Vague / catch-all names are not allowed. Avoid:

- Single letter variable names (except for iterator variables or in very short lambda expressions)
- Class names ending with `Helper`
- Method names starting with `Resolve` (use a more descriptive verb)

### Be precise

Symbol kind | Vague name | Better name | Reasoning
--- | --- | --- | ---
Method | `FindFiles` | `FindJsonFiles` | What kind of files?
Local variable | `staged` | `stagedImageIndex` | "staged", a past participle, could be interpreted as a verb (boolean) or a noun (object). The clearer version of the name clearly indicates the type and important attributes about the variable as well.

- Do not abbreviate domain nouns.
  - For example, `PendingImageIndex` is better than `PendingIndex` if it's related to a type called `ImageIndex`.
- When calling a method or constructor that contains two or more parameters of the same type, disambiguate them using argument names.
  This prevents unintended bugs in callers when renaming or reordering parameters.

### Conventions

Symbol kind | Naming pattern | Use for
--- | --- | ---
Method | `Create` | Static factory methods (prefer constructors where possible).
Method | `.*Async` | All `async` methods or methods returning `Task<>`.
Method | `Try.*` | Methods that return `bool` for success and hand back their result through an `out` parameter (annotate nullable results with `[NotNullWhen(true)]`).
Type | `.*Command` | CLI commands.

Special rules for string parameter and variable names:

String value contains | Variable name must match
--- | ---
File path | `.*FilePath`
Directory path | `.*DirectoryPath`
