# Getting started

Twig separates a provider connection, a local workspace mirror, and user-wide
saved Benches. Initialization does not import your backlog or choose a Bench.
Run at a fresh Git worktree root with no `.twig` directory.
First select an installed [server](server.md) and run `twig server start`.
Closing a CLI command or Canvas view leaves the shared server running;
use `twig server status -o json` to inspect readiness without starting anything,
and `twig server stop` when you intend to shut it down.
See the [server command reference](commands/system/server.md) for output formats
and failure behavior.

## Choose a provider

### Azure DevOps

```sh
twig auth login --identity work
twig connection add --provider ado --org contoso --project MyProject
twig connection bind --provider ado --org contoso --project MyProject --identity work
twig init contoso MyProject
twig show 12345 --refresh
```

Replace the example coordinates and ID. `auth pat` is the alternative enrollment
route. `init` uses the identity bound to the registered connection, not the last
login. Binding a connection does not switch an initialized worktree's account.
See [authentication](features/authentication.md).

### GitHub

The [installed execution v2 hold](architecture/cold-cutover-qualification.md)
applies to this flow. Neither a regular source build nor an isolated
qualification owner makes `init` runnable. After activation, the intended flow
is to use `gh auth login` separately, then name the account:

```sh
twig init --provider github --host github.com --repository owner/repo --account my-account
twig show 42 --refresh
```

The account name is explicit; the ambient token environment or whichever `gh`
account happens to be active does not replace that selection.

### Twig provider

```sh
twig init --provider twig --database personal
twig process
twig seed new --no-parent --type Twig.Item --title "First item"
twig seed view
```

This provider needs no remote tracker credentials. Choose a named database
explicitly; there is no default. Each name identifies an isolated, owner-local
authority, separate from each workspace's client mirror. Multiple repositories
can share published items by initializing against the same name. The selection
is declared as `nativeDatabase` in `twig.json`; changing that declaration cannot
rebind an initialized workspace to another database.

Its schema has `Twig.Title`,
Markdown `Twig.Description`, and `Twig.State` with Open, Active, and Closed values.
These are this provider's explicit schema, not defaults imposed on ADO or GitHub.
No assignee, comment, or relationship capability is implied.

## Read and organize work

```sh
twig show 12345 --refresh
twig show 12345
twig query --title "authentication"
twig process
twig bench create MyWork
twig workspace --bench MyWork
```

Use real IDs from your provider. `show` is cached unless you request `--refresh`.
Queries can perform provider reads. A Bench is a saved selection, not an
automatically populated "assigned to me" view. Creating one does not select it.
See [Benches and context](features/workspace-bench-context.md).

## Change work deliberately

Read `twig <command> --help` first. `update`, `state`, `note`, `batch`, and `patch`
can write to the provider immediately through Core; they are not merely a local
editing buffer. Seeds remain local until explicitly published.

For file-based work use the [plan lifecycle](features/plans.md):

```sh
twig plan validate --file change.json -o json
twig plan preview --file change.json -o json
twig plan apply --file change.json -o json
twig plan status --file change.json -o json
```

The file must use the current canonical Core format and belong to this workspace's
connection. Older plan JSON is not translated. Recheck affected items with
`show <id> --refresh` and inspect unresolved journal outcomes before any retry.

For scripts, single-item mutations require `--id` with structured output.
Targeted reads need an explicit ID in every output format. The CLI does not
inherit an active item or Bench from a previous command or an open view.
Use actual discovered field, type, and state references.

## Provider differences

| Provider | Important boundaries |
| --- | --- |
| ADO | Discovers the connected process. Native atomic batches can combine transitions and their required fields. Targeted trees, navigation, editing, and Bench planning have retained ADO routes. |
| GitHub | Numeric issue locators resolve within the pinned repository. CLI queries support title/body/state with at most 100 total candidates; larger acquisitions refuse rather than claim completeness. Tree/navigation/editor/chain/sync conveniences are not qualified. Writes are observed-non-atomic; external workflow rules are not discovered. |
| Twig provider | Uses a durable local authority with an explicit small schema. Local authority is not the workspace cache. Do not infer ADO/GitHub capabilities. |

The [GitHub provider reference](../src/Twig.Providers.GitHub/README.md) distinguishes
adapter capabilities from the narrower CLI surface.

## Existing or partial local state

`init` creates `.twig/core.db` and its workspace marker. It refuses an existing
`.twig` directory, database, or SQLite sidecar rather than migrating, resetting,
or adopting it. A custom `--core-store <new-absolute-file>` needs an existing parent;
protect custom files and sidecars outside `.twig` from Git separately.

For disposable developer data, use a fresh worktree and, when needed, a fresh
explicit `TWIG_USER_HOME`. Discard only identified Twig application data.
Credentials and upstream items are not reset targets. If a write outcome is
uncertain, retain its original plan and evidence: a new workspace does not
establish what happened or make replay safe.
