---
category: Fixed
---

- **Fixed:** The experimental `find_type_consumers` response now includes `totalCount` and `hasMore` so callers can detect when the requested limit omits matching files. The existing `count` still describes returned items. Closes `find-type-consumers-limit-silent-truncation` and `find-type-consumers-no-pagination-metadata`.
