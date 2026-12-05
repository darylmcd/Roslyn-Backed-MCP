---
category: Fixed
---

- **Fixed:** Experimental `find_type_consumers` now reports `invocation` for actual static method calls. Static field and property reads, method groups, and calls through delegate-valued members are classified as `other`. Linked source contributes the kind from each project's active references.
