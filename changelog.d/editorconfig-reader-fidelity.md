---
category: Fixed
---

- **Fixed:** EditorConfig reads now report empty option values and recognize Roslyn's Unicode line separators. EditorConfig option and diagnostic-severity writes update existing assignments in place while preserving those separators. `dotnet_diagnostic.severity` is no longer treated as a built-in option.
