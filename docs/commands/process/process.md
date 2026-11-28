---
command: process
group: process
summary: List discovered Core type references and explicit schema gaps.
stability: stable
mutates: none
---

# `twig process`

## Behavior

Acquires the pinned provider's actual Core schema and lists its types. Use the
listed references to explore a type or scope a machine description.
With a type argument, uses [`process <type>`](process-type.md).
References, states, fields, rules and known gaps come from discovery, never
an assumed ADO template. A native API shape is not proof of runtime permission.
ADO Boolean defaults and rule operands encoded as `"0"`/`"1"` or
`"False"`/`"True"` are normalized to typed false/true values. Other encodings
refuse discovery rather than inventing a default.

## Effects

Discovers provider schema on every invocation. `--refresh` remains accepted for
compatibility but does not change the read. No work-item sync, mutation or active
selection.

## Failure modes

Unavailable native admission/schema refuses.
The overview also supports JSON. For automation that needs a versioned Core
projection, use [`process description -o json`](process-description.md).
