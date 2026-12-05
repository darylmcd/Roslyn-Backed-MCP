---
category: Fixed
---
- **Fixed:** Standalone `extract_interface_preview` refuses changes that introduce compiler errors. **Migration:** Handle the preview refusal before attempting apply. Resolve the reported errors or select members that can be declared in an interface in the source project, then preview again.
