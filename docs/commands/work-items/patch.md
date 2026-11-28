---
command: patch
group: work-items
summary: Apply a discovered typed field object to one explicit published target.
stability: stable
mutates: ado
---

# `twig patch`

```sh
twig patch --id 12345 --json '{"System.Title":"New title"}' -o json
```

## Behavior

Requires an explicit positive target and exactly one JSON object source,
`--json` or `--stdin`. Use a positional ID or `--id` for human output;
use `--id` for machine output. The Core adapter does not patch unpublished seed aliases.

Actual discovered fields determine supported JSON value conversion.
Use JSON numbers for numeric fields, booleans for boolean fields, and arrays
of strings for string-list fields. `null` explicitly clears a field when the
provider allows it. Omitting a field requests no explicit change to that
field; provider rules still apply. Compatible string values are also parsed
according to the field type. For HTML fields,
Markdown is converted to HTML by default; `--format raw` passes the text
through unchanged.
Unknown, duplicate, read-only or invalid values refuse rather than warning and
continuing. Fields form one Core Batch under observed revision/schema/policy
evidence. ADO applies the fields in one revision-checked request; GitHub
observes the current revision but does not guarantee atomic application.

## Effects

Can publish immediately and persist the original digest/attempt/verification.
No old conflict-resolution UI, automatic overwrite, or residual-note flush.

## Failure modes

Invalid/empty JSON, missing target, unsupported conversion, unmet coupled rules,
revision/admission changes or unresolved effects fail.
Use [`batch`](batch.md) for explicit named state/field composition.
