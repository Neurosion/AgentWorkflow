# Workflow viewer

The workflow viewer is a static web page that shows a [workflow export](workflow-export.md): one map of every item type, tabs to pick a type, a panel with the details of the selected state, and the definition source beside them. It is the folder `viewer/` in the repository. It needs no build step, no server and no network access except the address you ask it to load.

## View a definition file

`aw view` opens a workflow definition in the viewer in one step, with no export file to make or host:

```sh
aw view --file samples/kanban.workflow.yaml
```

It loads the file with the checks `validate-workflow` uses to load it, then serves the viewer and that one workflow, and your default browser opens on it without the load controls. Press Ctrl+C to stop; the address then stops responding.

- The server listens on loopback only, so the address works on this computer alone.
- `--no-open` prints the address and opens no browser.
- A file that does not load prints its errors, and nothing is opened or served.
- A definition that needs further settings to load takes them as `validate-workflow` does, for example `--commands` for a command catalog and `--repo-root` for the repository location. From a clone of this repository:

```sh
aw view --file samples/agentworkflow.dogfood.workflow.yaml --commands samples/commands.yaml --repo-root <abs path of the clone>
```

The page shows the file as it was when the command started. Restart the command to see later edits. All options: [CLI reference](cli-reference.md).

## Export a workflow

```sh
aw export-workflow --file samples/kanban.workflow.yaml --out kanban.json
```

`--out` names the file to write. Without it the file is written beside the input with a `.json` extension. See [workflow export](workflow-export.md) for the full command and the format.

The viewer reads export format version 2 only. A version 2 file holds the definition file's name and text (`sourceFile`, `source`), the term glossary (`glossary`), the top types (`topTypes`) and who may file them (`creators`), as [workflow export](workflow-export.md) describes. A version 1 file is refused with `export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.` Export it again with the current `aw`.

Limits: 5 MB per file and 1,000 states across all types; see [When a load fails](#when-a-load-fails).

## Open the viewer

Open `viewer/index.html` in a browser straight from disk, or serve the `viewer/` folder from any static web host. A copy of the folder works anywhere; the files do not depend on their location.

What the page shows depends on the `url` parameter in its own web address:

- With `url` only the workflow shows: there is no `Open file`, address box or `Load`.
- Without `url` you can pick a file, drop one or enter an address.

## Load a workflow

Three ways load an export when the viewer address has no `url`. Each one replaces the view as a whole.

- **Pick a file.** Select `Open file` and choose the exported `.json` file.
- **Drop a file.** Drag the file onto the page.
- **Enter an address.** Type the address of an export in the address box and select `Load`, or press Enter.

A view opened with `url` is a linked view. It hides the load controls while the export loads and after. Dropping a file on a linked view does nothing. Loading by address puts `url` in the viewer address, so reloading the page after a load by address opens the linked view, without the load controls.

The viewer can also load an address given in its own web address, with the `url` parameter:

```text
viewer/index.html?url=https://example.org/kanban.json
viewer/index.html?url=../workflows/kanban.json
```

An absolute address must start with `http:` or `https:`. A relative address is resolved against the address of the viewer page, so `?url=../workflows/kanban.json` on `https://user.github.io/AgentWorkflow/viewer/` loads `https://user.github.io/AgentWorkflow/workflows/kanban.json`. A relative address needs a page served over `http:` or `https:`; a page opened from disk has no such base, so use an absolute address there.

The host of the export must allow cross-origin reads (CORS), because the viewer fetches the file from the browser. `raw.githubusercontent.com` and GitHub Pages do. A host that does not allow it gives the message `the address could not be fetched (offline, or the site does not allow cross-origin reads).`

A page served over https cannot load an http address: the browser blocks it as mixed content and the viewer shows the could-not-be-fetched message. Use an `https:` address from an `https:` page.

## What the view shows

The page has a top bar, a row of type tabs and three panes side by side: the diagram, the details of the selected state and the definition source. Nothing is selected when a workflow first loads (`All types`), unless the link names a type and state (see [Share a view](#share-a-view)).

- The workflow id and its roles.
- The [opening explanation](#opening-explanation) of the definition, when it has one.
- A tab for each item type, with the type's description under the tabs when the workflow has one.
- The diagram, the details pane and the source pane described below.

All text comes from the export. The viewer shows it as plain text and never as HTML.

## Controls

| Control | What it does |
|---|---|
| `Open file`, the address box, `Load` | Load an export. Not shown when the viewer address holds `url`, unless that load fails. See [Load a workflow](#load-a-workflow). |
| `How workflows work` | Opens a page on how workflows work in general. See [How workflows work page](#how-workflows-work-page). |
| `Key` | Shows or hides the list of terms and symbols. See [Key](#key). |
| `Copy link` | Copies the viewer address with the export address, type and state. Disabled for a picked or dropped file. |
| `All types` tab | Shows every type on the map and selects no state. |
| Type tabs | Select a type and its initial state. Selecting a type clears the picked roles, the picked part, the back path and the picked move. |
| Family sub-tabs | A row under the tabs, shown when the selected type is a top type with types filed under it, or is one of them. See [Tabs and families](#tabs-and-families). |
| `Expand all` | Opens every type region on the map. |
| `Collapse all` | Closes every region and returns to `All types`. |
| `+` (`Zoom in`) and `−` (`Zoom out`) | One step multiplies or divides the zoom by 1.2. The zoom stays between 0.08 and 2, and a step keeps the centre of the pane where it was. |
| `Fit` | Fits the whole drawing in the pane. |
| `Focus` | Zooms to the selected state, its neighbours and their lines. Shown pressed while on. Pressing again, or `Esc`, restores the zoom and scroll from before. |
| `Image` | Downloads the map as a PNG. |
| Line kind boxes in the legend | Show or hide `Creates`, `Runs` and `Checks` lines. |
| Role buttons in the legend | Pick roles; see [Roles](#roles). |
| `Show all roles` | Shown once a role is picked; clears the picked roles. |
| `Back` | Goes to the state before the last `View →` or arrow key move. Disabled until there is one; with nothing to go back to it does nothing. |
| `Download` (Configuration pane) | Saves the definition source as a file. |
| `«` and `»` (pane headers) | Fold a pane to a labelled strip (`Diagram`, `Details`, `Configuration`). Select the strip to restore it. The last open pane cannot be folded: its button is disabled. |
| Dividers between panes | Drag to resize. Only the two panes beside the divider change. |

### Keys

Keys act when no text field has focus. While you type in the address box (or any text field) the keys below are ignored and the field gets them as usual. A key with `Ctrl`, `Alt` or `Meta` held is ignored.

| Key | What it does |
|---|---|
| Right arrow | Follows the next forward move of the selected state, along the main path of the type, and puts the state you left on the back path. Does nothing when the state has no forward move. |
| Left arrow | Same as `Back`. Does nothing when the back path is empty. |
| `Esc` | Undoes one layer per press, in this order: (1) `Focus`, which restores the view from before; (2) dimming and the picked part (`Bright states use “…”. Esc clears.`); (3) the picked move; (4) with no state selected, the selection of a type: back to `All types`. |

`Esc` with a selected state and nothing left to undo (no focus, no dimming, no part, no picked move) does nothing. It never deselects the state; select another type or `All types` to do that.

Example: select a state, pick a part chip, press `Focus`. `Esc` restores the zoom but keeps the part lit. A second `Esc` clears the part and the dimming. A third `Esc` does nothing.

## Display names

A type can declare a `display:` name for readers, such as `display: Research (spike)` on the type `spike` ([workflow reference](workflow-reference.md#types)). Where the two differ, the page shows the display name with the identifier in small text: on the tabs, the details pane, the overview strip, the links and the sentences. Map region labels, the words on state boxes, map tooltips and the saved image show plain text, `Display name (identifier)`. A type without a display name shows its identifier alone. State and role names are always shown as written.

## How workflows work page

The header link `How workflows work` opens `how.html`. The page is the same for every workflow. It explains the parts of a workflow, the order of events in a move (guards, before, state change and do, effects, after) and what starts a move (a caller, an `on` event or an effect). The link opens in the same tab, and the page's `Workflow viewer` link returns to a viewer with nothing loaded. Use the browser's Back button to return to a view loaded by address.

## Key

`Key` in the header shows every glossary term and every diagram symbol with its meaning, as text on the page. Press it again to hide the list. It is disabled until a workflow has loaded.

## Opening explanation

A definition that begins with a `#` comment block, from its first line, has that whole block shown above the tabs. A line holding only `#` starts a new paragraph. A definition without such a block shows nothing there.

## Type relations

With no type selected, the details pane lists every type with its description and the types it `Creates`. `View →` opens a type. Select a type's name in this list to see its links instead:

- `Creates`, `Runs` and `Checks`: what its moves do to other types.
- `Created from`, `Run from` and `Checked from`: which moves of other types do that to it.

Each entry names a type, a state and a trigger, and selecting it opens that move. A type with no links says `No links to other types.` Selecting the name again, or opening a type, closes the links.

## State facts

The top of the details pane, above the moves, holds:

- An explanation of the state: the description in the definition, else a sentence the viewer writes from the state's moves. A move card does the same for its move. A type shows only a description from the definition.
- `Worked by`: the roles that can claim an item in the state.
- `Labels`: the derived names that can apply in the state, each with the conditions that all have to hold.
- `Closes`: the kinds of record that the state's moves mark as dealt with.
- `Reads`, `Parent reads`, `Writes` and `Comes from`.

## Move order

The cards of a state are listed in this order:

1. Claim moves.
2. The main forward move: the one that goes to the next state on the type's main path, else the first forward move in the definition.
3. Other moves that change the state.
4. Moves that stay in the state.

Moves in the same group keep their definition order. The `From any open state` list follows, in the same order.

## The map

One region for each type, all on one map, so the whole workflow is visible at once. A region shows `starts <state>` and `ends <states>` while closed.

- **Open and close regions.** Select a region's bar (Enter or Space with the keyboard) to open or close it. The map lays itself out again with only the open regions. `Expand all` and `Collapse all` do every region at once.
- **States.** One box for each state. The initial state is tagged `start`. A terminal state has a dashed border and the tag `end`. Role marks on a box show which roles act in that state. A box also says which types its state `Creates`, `Runs moves on` and `Checks`; hiding a line kind hides those words too. Select a box (Enter or Space), or double-click it to select and `Focus`.
- **Pan.** Drag the background. A click on the background without a drag clears the dimming; a drag keeps it.
- **Zoom.** `+`, `−` and `Fit`.
- **Lines.** Moves between states are lines; several moves with the same route draw once. Each move name on a state line is labelled on its own, placed apart from the other labels, and the saved image puts every label where the screen does. See below.
- **Lit and dimmed.** Hover or select a state or a line: it, its neighbours and the lines that touch it stay bright, the rest dim. A picked role or a picked part lights what it uses.

### Line kinds

| Kind | Meaning |
|---|---|
| `Creates` | From a move to a type whose items that move files. |
| `Runs` | From a move to the effect it fires on items of another type. |
| `Checks` | From a move to a guard that reads the state of related items. |

`Creates`, `Runs` and `Checks` have a box each in the legend; clear a box to hide that kind. The picture you download leaves hidden kinds out of its line key.

Move kinds, shown on each move card: `Forward`, `Send back`, `Pause`, `Ending` and `Stay`. A move with the same trigger and target on at least 75 percent of the states that can still move on, in a type with at least 2 such states, is shown once in a `From any open state` section of the details pane instead of on every state.

### Roles

The legend lists the roles that act in the shown type. Each role has its own colour and shape, the same on the map and on the cards.

- Pick a role: the states and moves where it may act stay bright and the others dim.
- Pick another role: the lit set is the union of both.
- `Show all roles` clears the picks. Selecting a type clears them too.

## Tabs and families

- The first row holds `All types`, then the top types: the types the export lists in `topTypes` (the types that have a create offer), then the types no other type files, in type order.
- When the selected type is a top type, or is filed under one, a second row (the family sub-tabs) lists the types filed under that top type, grandchildren included.
- Under the tabs, an overview strip says how the type starts: `Filed under <types> · Starts in <state>`, or `Created by <roles> · also filed under <types> · Starts in <state>`, or only `Starts in <state>`.

## The details pane

For the selected state: its name, a `Initial` or `Terminal` mark, the states it `Comes from` (each a link), and a card for each move. Select a card head to open it; open it again to close it.

- **Move card.** Trigger, where it goes (`→ <state>`, `stays in <state>`, `stays here`, or `↩ returns to where it paused`), the move kind, the roles allowed, an explanation, and the `On`, `When`, `If`, `Before`, `Do`, `After`, `Changes` and `Lease` rows when the move has them. An open card adds the fields of its `Output`, the parts it `Writes`, the types it `Creates` (each a link), the parts it `Reads` and `Parent reads`, and where the source `Defined in` it (lines you can select to scroll the source pane).
- **Roles in words.** A move open to every role says `any role`, and a move for the holder of the claim says `whoever holds the item`. Otherwise the card names each role with its own colour and shape, as the overview strip and the header do.
- **Rows in words.** `When` holds the comparisons of a submitted value and `If` every other condition, including other tests of the submission. A condition the viewer has no words for is shown by its name. A step is shown by name, with the engine's wording for a built-in or the `description` the command catalog gives it ([workflow reference](workflow-reference.md#catalog)). `Changes` says what the move does to other items. `On` says what sets off a move that the engine makes or that another move fires, through an effect or a step that runs after it, with a link to each move that does.
- **Closed card marks.** `End` marks a move to a terminal state. `Edits` names the parts that a move stores while the item stays in its state.
- **State links.** `View →` on a card, a `Comes from` link and the right arrow key go to another state of the type and add the state you left to the back path. `Back` and the left arrow key return along that path, newest first. A type tab or `All types` resets the path.
- **Part chips.** A part name in `Output`, `Writes`, `Reads` or `Parent reads` is a chip; a dashed chip is optional. Select a chip to light every state that reads or writes that part, with the message `Bright states use “<part>”. Esc clears.` Select it again, or press `Esc`, to clear.
- **No moves.** A state with no moves says `No moves out of this state.`

## The source pane

The pane shows the definition file (`sourceFile` in the export) with line numbers. Keys, quoted text, numbers, comments, state names and role names each look different.

### Highlighted lines

Selecting a state or a move marks the lines that define it and scrolls the first one into view. A trigger that only a `shared:` entry holds marks that entry. Flow-style YAML is not marked.

A move can be built partly from rules elsewhere in the file: a template under the root `actions:`, the state's `output:` or a `shared:` entry. Selecting the move marks those lines differently from its own, and `Defined in` on its card names each source, for example `actions > leave` or `shared > in: non-terminal`.

Pointing at a part of a move card, such as its destination, its roles or a row, highlights the lines that define it.

### Linked lines

Select a line inside a state to select that state, or a line inside a move to select that move. A line that belongs to neither, such as one under `shared:` or the root `actions:`, changes nothing.


- The pane shows at most 20,000 lines, then `Showing the first 20000 of <n> lines. Download the source for the rest.`
- `Download` saves the whole source under the file name of the definition, for example `default.workflow.yaml`, as plain text.

## Motion

Every change of view moves; every movement lasts under half a second.

- **State change.** Selecting another state (a click, the arrow keys, `Back`, a `View →` link or a tab) fades the new highlight in on the map, fades and slides the detail panel content in (250 ms), and scrolls the configuration panel to the defining lines with an eased glide (250 ms).
- **Action unfold.** Picking a move card unfolds its details (200 ms).
- **Fades.** Highlight colour and dimming changes fade (150 ms): the picked card, dimmed cards, tabs, role buttons, buttons, the lit lines of the configuration panel, and the dimming of the map when a state is selected, a role is picked or the pointer hovers a state.
- **Reduced motion.** With the system setting `prefers-reduced-motion: reduce`, all of the above stop: the view changes at once and the panels jump to their lines. Dragging, zooming and fitting the map never animate.

## Downloads

- **PNG.** `Image` saves the map as it is now, with the line key, named after the definition: `default.workflow.yaml` gives `default.workflow.png`, `kanban` gives `kanban.png`. It is drawn in the page from the layout; no image is fetched from anywhere.
- **Source.** `Download` in the Configuration pane, described above.

## Terms

A label that is a glossary term shows its meaning in a tooltip when you hover it or move keyboard focus to it (Tab). The tooltip is plain text. A label that is not a term has no tooltip. The terms come from the export (`glossary`) and name no type, state or role of any workflow. Every term:

| Term | Meaning |
|---|---|
| `Type` | A kind of item the workflow tracks. Each type has its own states and moves. |
| `State` | A stage an item of a type can be in. |
| `Move` | A step that takes an item out of a state, usually into another one. |
| `Role` | A named kind of actor. A move lists the roles allowed to make it. |
| `Claim` | A move that gives the actor a lease on the item and shows the actor the parts it needs. |
| `system` | The engine itself. It makes moves that no actor makes by hand. |
| `Initial` | The state a new item of the type starts in. |
| `Terminal` | A state an item does not leave. The item is finished there. |
| `Creates` | A line from a move to a type whose items that move files. |
| `Runs` | A line from a move to an effect it fires on items of another type. |
| `Checks` | A line from a move to a guard that reads the state of related items. |
| `Forward` | A move that goes on toward the end of the type's main path. |
| `Send back` | A move that returns an item to an earlier stage. |
| `Pause` | A move that sets the item aside and later returns it to the state it left. |
| `Ending` | A move that finishes the item early, outside the main path. |
| `Stay` | A move that leaves the item in the same state. |
| `From any open state` | Moves with the same trigger and target on nearly every state that can still move on, shown once. |
| `When` | The submitted value that picks this move. |
| `If` | Conditions that must hold before the move may happen. |
| `Before` | Steps that run ahead of the move. A failing step stops the move. |
| `Do` | Steps that run as part of the move. |
| `After` | Steps that run once the move has taken effect. |
| `On` | The kind of event that fires the move. |
| `Output` | What the actor submits with the move. |
| `Writes` | The parts of the item that the move stores from its output. |
| `Lease` | How long a claim holds the item for one actor before it can be taken by another. |
| `Defined in` | The definition file that holds this workflow. |
| `Reads` | The parts of the item that the actor sees when holding a claim here. |
| `Parent reads` | The parts of the parent item that the actor sees when holding a claim here. |
| `Comes from` | The move or event that leads into the state. |
| `Created by` | The roles that may file new items of the type. |
| `Filed under` | The types whose moves file items of this type. |
| `Starts in` | The state a new item of the type begins in. |
| `Changes` | What a move does to other items. |
| `Labels` | Names the engine works out for an item from its own facts and those of related items. They are not states. |
| `Worked by` | The roles that can claim an item in this state. |
| `Closes` | The kinds of record that a move in this state marks as dealt with. |
| `End` | Marks a move that leads to a state an item does not leave. |
| `Edits` | The parts that a move stores while the item stays in the same state. |
| `Inherited` | Lines of the definition that add to a move from somewhere else in the file. |


## Share a view

Selecting a type or a state updates the viewer's own web address, for example:

```text
viewer/index.html?url=https://example.org/kanban.json&type=card&state=doing
```

`Copy link` copies that address. Opened in another browser window it loads the same workflow with the same type and state selected. A `type` or `state` that the workflow does not have is not an error. An unknown `type` shows the first type with its initial state, and the notice names the type; a `state` given with it is not applied, and the notice says so. An unknown `state` for a known type shows that type's initial state, and the notice names the state.

A picked or dropped file has no web address. The address loses its `url` parameter and `Copy link` is disabled. The viewer shows: `A picked file has no web address to share. Host the file and load it by address to share the view.`

## Open shared links with care

Opening a link that holds `?url=` makes your browser fetch the address chosen by whoever shared the link. Open links only from people you trust. The viewer sends no cookies and no referrer, makes one request with no retry, and stops at 5 MB. The fetched text is shown as text only.

## Framing

Other sites can embed the viewer page in a frame. This is accepted. GitHub Pages, which hosts the page, cannot send a header that forbids framing, and a policy set inside the page cannot forbid it either: the frame-ancestors directive is ignored in a content security policy set by a meta tag. The page holds no secrets and no action that changes anything, so a framed copy exposes nothing a direct visit does not.

## When a load fails

A failed load never leaves a half-shown workflow. The previous view is cleared and the page shows `Could not load <file name or address>: <problem>`. The viewer never shows a local file path, only the file name.

When the address came from `url`, the load controls come back so you can load something else. They stay until the page is reloaded.

| Problem | Meaning |
|---|---|
| `only http and https addresses can be loaded.` | The address uses another scheme, such as `ftp:`, `data:`, `file:` or `javascript:`. |
| `the address could not be fetched (offline, or the site does not allow cross-origin reads).` | The request failed: no network, the host does not allow cross-origin reads, or an http address was requested from an https page. |
| `the server answered <status> <text>.` | The server answered outside 200 to 299, for example `the server answered 404 Not Found.` When the server sends no status text the message is `the server answered 404.` |
| `larger than 5 MB.` | The file or the response is over 5 MB, counted in bytes: the limit is 5,242,880 bytes. When the server declares a size over the limit, the body is not read. Otherwise reading stops once the limit is passed. A picked file is checked by its size. |
| `the content could not be read.` | The browser could not read the file or the response body. |
| `not JSON: <parser message>.` | The text is not JSON. |
| `not a workflow export: format must be agentworkflow.workflow-export.` | The `format` key is missing or has another value. |
| `not a workflow export: formatVersion must be the number 2.` | The `formatVersion` key is missing or is not a number, for example the text `"2"`. |
| `export format version 1 is not supported (this viewer reads 2). Export the workflow again with aw export-workflow.` | The file is an older export (a number below `2`). The viewer reads format version 2 only and never opens older files: run `aw export-workflow` again with the current tool. |
| `export format version 3 is not supported (this viewer reads 2).` | The file is from a newer format than this viewer reads. |
| `<json path>: <problem>` | The shape is wrong. The path names the first problem, for example `types[0].states[1].moves[0].roles: expected a list of names.` When there are more, the message ends with a count, such as `(2 more problems)`. |
| `types[0].initial: state dne is not in type card.` | An `initial` or a move `to` names a state its type does not have. The same message form covers a move: `types[0].states[0].moves[0].to: state dne is not in type card.` |
| `too many states: <n> (this viewer shows at most 1000).` | The export holds more than 1,000 states, counted across all types. Nothing is drawn. `<n>` is the count, for example `1001`. |
| `types: no item types to show.` | The export holds `types: []`. The format allows an empty list, but the viewer has nothing to draw. |

A version 2 export must hold `sourceFile` (a file name, no path), `source`, `glossary`, `topTypes` and `creators`; a missing or wrongly shaped key is reported by its path, for example `source: is required.` The viewer ignores keys it does not know, so a newer export with extra keys still loads.
