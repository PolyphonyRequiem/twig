---
command: help
group: configuration
summary: Read offline root, group and leaf help matched to the installed executable.
stability: stable
mutates: none
---

# `twig help`

```sh
twig --help
twig --help-all
twig plan --help
twig plan apply --help
twig help bench rules
twig --skill operations
```

## Behavior

Offline discovery without workspace, authentication or network.
ConsoleAppFramework supplies declared syntax/defaults; embedded command Markdown
supplies behavior/effects/failures. Some retained declarations/examples still
describe retired options, so the [current catalog](../README.md) and actual
admission boundary take precedence.

`--help-all` lists generated command syntax without checking runtime availability.
Installed server execution is held pending cold cutover, and an explicitly
selected fixture owner admits only its supported routes.
`--skill` prints the executable-matched foundation and optional
`operations`, `changes` or `presentation` reference. Bundled older presenter
guidance cannot qualify retired captured UI/preview flags.

Use `twig --help` for discovery without data-command effects. An empty command
does not resolve a previously selected work item.

## Effects

Help/skill printing never initializes data, selects credentials, installs
companions or executes the requested work operation.

## Failure modes

Unknown commands/topics return nonzero.
An option following `--` remains argument data, not a help request.
