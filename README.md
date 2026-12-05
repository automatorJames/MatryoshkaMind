# MatryoshkaMind

A thin, opinionated wrapper around Claude Code for *understanding* things. Ask a question; when part of the answer is still dense, **drag-highlight it** and it unpacks right there, nested in place like a doll inside a doll. Keep going, as deep and as wide as you like, all at once.

## Run it

Prerequisites: .NET 10 SDK and Claude Code installed and signed in (`claude` on PATH; it runs on your subscription).

```powershell
dotnet run --project src/MatryoshkaMind
# → http://localhost:5217
```

Everything is configured in the app (**Settings**), not in config files. State lives in `%LOCALAPPDATA%\MatryoshkaMind` (a development run uses `MatryoshkaMind.Dev` on port 5218; override with `MM_DATA_DIR` / `MM_PORT`).

To run it as a Windows service (published Release build on http://localhost:5217, starting with Windows), see [scripts/service/README.md](scripts/service/README.md). It can also be reached from your phone through a Cloudflare Tunnel, behind a password: [Remote access](scripts/service/README.md#remote-access).

## Using it

| Gesture | What happens |
| --- | --- |
| drag-highlight | Unpack in simpler, more fundamental terms (selections snap to whole words; the live preview shows exactly what will be sent) |
| hold **Shift** while releasing | …as an illustration |
| hold **Ctrl** | …just the gist / a quick definition |
| hold **Alt** | …as a concrete toy example |
| hold **Ctrl+Shift** | …restated in fewer / different words |
| hold **E** | …its origin: why is it called this? (etymology, acronym expansion, eponym) |
| hold **Q** | Ask anything: a popup takes your own question about the phrase (combines with other modes) |
| hold **A** · **I** · **S** · **N** · **C** · **P** | Analogy · in My terms (your field) · Step by step · decode Notation · In code · Prerequisites |
| hold **Z** · **V** · **W** · **G** · **R** | Big picture (zoom out) · Contrast (vs. what it's confused with) · Why it matters · Pitfalls · Precise |
| **Esc** or **right-click** while still dragging | Abandon the highlight; nothing is sent |
| **Esc**, **Ctrl+C**, or the ✕ cancel chip (first 6 s) | Undo an accidental unpack (Ctrl+C also copies the text) |
| click a highlighted phrase | Fold / unfold its card |

Modes are data, editable in Settings → Highlight modes: each is a guidance snippet for the unpacker plus a name, glyph, description and key. Edit the built-ins (with reset), add your own (they work with keys, chords and every card's ＋ menu), reorder, or disable them. Bindings: any key works (not just modifiers), and held bindings combine (Shift+Alt = illustrated example). A chord beats its parts.

Each card has tabs (several takes on the same phrase), **＋** for another mode, **?** to type your own question about the phrase, **✓** to mark it understood, **⤢** to zoom in with a breadcrumb trail, and ↻ / ✕. Keyboard: `↑/↓` (or `j/k`) move between cards, `←/→` fold/unfold, `Enter` toggles, `z` zooms, `g` marks understood, `/` focuses the composer. A letter that is also a mode key acts when tapped (on release); held while dragging, it picks the mode.

Per answer: **Re-fold** (rewrite the answer weaving in everything you unpacked), **Quiz me** (three understanding checks), **Export** / **Save to library** (Markdown study notes), plus the **Doll map** side panel showing every tree with explored/understood status.

**Palette** (Settings): seven named themes (Lacquered Matryoshka, Khokhloma, Gzhel Porcelain, Abyssal Glow, Moss & Ember, Neon Dusk, Ink & Saffron), and every one of the ten key colours is editable; everything else (raised panels, borders, gold leaf, highlight tints, the folk pattern, the dolls, even generated illustrations) derives from them.

The **Glossary** collects every short phrase you've unpacked; those terms get a dotted underline wherever they reappear (hover to recall your gist), and the model is told you already know them.

## How it works

- **Engine.** Every model call is a headless `claude -p --output-format stream-json` run with a replaced system prompt (`Claude/Prompts.cs`), isolated from your Claude Code settings, hooks, and MCP servers. The main thread is a real, continuing conversation: each root question resumes a *fork* of the previous turn's saved Claude Code conversation, so documents read and research done stay in context (and in the prompt cache), and each turn's result is kept as its own snapshot, so regenerating or editing a turn forks from the turn before it. With no snapshot to continue (first question, older turns, a missing transcript) the earlier turns are replayed as text. Each highlight is an independent, stateless run on the expansion model, in parallel up to a configurable limit. The root acts as orchestrator: each new question carries a digest of what you unpacked and marked understood under earlier answers, and every expansion knows the drill-down path above it and the other phrases you've already unpacked.
- **Rendering.** Answers are split into insertion points (top-level blocks and individual list items, `Rendering/MarkdownBlocks.cs`); a card is inserted after the block where its highlight ends. Highlights are painted with the CSS Custom Highlight API (`wwwroot/js/mm.js`), so Blazor-rendered markup is never mutated. Illustrations run in sandboxed, CSP-locked iframes.
- **Usage bar** mirrors the terminal status line: model · effort · ctx% · cost-weighted tokens (session + this round) · 5h% ↺ · 7d% ↺ · projected weekly burn, read from Claude Code's `rate_limit_event`s.
- **Library.** Configured folders are indexed locally (SQLite FTS5, `Library/`) for .txt/.md/.docx/.doc (and optionally text PDFs), with wildcard exclusions and secret redaction. Claude reaches it through an in-process MCP server (localhost-only, per-launch bearer token): `search_library`, `read_document`, `list_documents`, `library_overview`, and `save_note`, which can only *create* Markdown files in the `MatryoshkaMind` subfolder of the first library folder. Opt-in, budget-capped AI summaries and an editable "About me" profile (draftable from library statistics) improve recall and help MM speak in your terms.

- **Code.** Set a source directory in Settings, and the **Code** page lists the repos under it. Sending one to the chat pins it as a chip: until the chip is closed, each question tells Claude to refer to the relevant files, through read-only MCP tools (`list_code_files`, `search_code`, `read_code_file`, in `Code/`). Each run gets a grant for just the repos pinned to its chat; git-ignored and excluded files are out of reach and likely secrets are masked. Highlights get the same tools while a repo is pinned, and read whenever their reply depends on specifics of the code; with nothing pinned they are tool-less.

## Tests

```powershell
dotnet test
```
