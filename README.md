<div align="center">

# 🪆 MatryoshkaMind

### Highlight anything you don't understand. It unpacks in place, like a doll inside a doll.

A local web app on top of [Claude Code](https://claude.com/claude-code), built for *understanding* things rather than just getting answers.

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![Blazor Server](https://img.shields.io/badge/Blazor-Server-512BD4?logo=blazor&logoColor=white)
![Claude Code](https://img.shields.io/badge/runs%20on-Claude%20Code-D97757?logo=anthropic&logoColor=white)
![SQLite FTS5](https://img.shields.io/badge/search-SQLite%20FTS5-003B57?logo=sqlite&logoColor=white)

<!-- DEMO VIDEO: put the github.com/user-attachments/assets/... URL on its own line here -->

</div>

---

## The idea

Every explanation has a few phrases that are still too dense: a term you half know, a step that gets skipped, a symbol nobody defined. In a normal chat you'd ask a follow-up, and the answer you were reading scrolls away.

In MatryoshkaMind you **drag-highlight the phrase**, and its explanation opens *right there*, nested inside the answer. Highlight something inside *that* and it nests again, as deep and as wide as you like, with several running at once. The result is a tree of understanding that you can fold, explore, quiz yourself on, and save.

## Highlights

- 🪆 **Unpack in place.** Highlight a phrase to get a nested card, with no scrolling and no lost context. Hold a key while you release to pick *how* it's explained: **Shift** illustration, **Alt** toy example, **A** analogy, **E** etymology, **N** decode notation, **C** in code, **P** prerequisites, **Q** ask your own question… 20+ modes, all editable, and you can add your own.
- 🧵 **A real conversation underneath.** The main thread continues a genuine Claude Code session (forked per turn), so documents it read and research it did stay in context. Every unpack knows the path above it and what you've already explored.
- ♻️ **Re-fold.** Rewrite an answer so it weaves in everything you unpacked.
- ✅ **Quiz me.** Get three understanding checks on any answer. Mark cards understood, and the **Doll map** shows what you've explored and mastered.
- 📚 **Your library.** Point it at your folders (.md, .txt, .docx, PDFs). They're indexed locally with full-text search, and Claude can search and cite them through a localhost-only MCP server. Likely secrets are redacted.
- 💻 **Your code.** Pin a repo to a chat and answers (and unpacks) read its files through read-only tools. Git-ignored files are out of reach.
- 📖 **Glossary.** Every term you've unpacked is remembered and underlined wherever it reappears; hover to recall your gist.
- 🎨 **Folk-art themes.** Seven palettes (Lacquered Matryoshka, Khokhloma, Gzhel Porcelain, Abyssal Glow…). Change any of the ten key colours and everything else, illustrations included, derives from them.
- 📱 **On your phone.** An optional, password-gated Cloudflare Tunnel, with a one-column layout and long-press to unpack.
- 📊 **Usage at a glance.** A status bar mirrors Claude Code's: context %, cost-weighted tokens, and 5-hour/7-day limits with projected weekly burn.

## Quick start

**You need:** the [.NET 10 SDK](https://dotnet.microsoft.com/download), and [Claude Code](https://docs.claude.com/en/docs/claude-code/overview) installed and signed in (`claude` on your PATH). It runs on your Claude subscription; no API key is needed.

```powershell
git clone https://github.com/automatorJames/MatryoshkaMind.git
cd MatryoshkaMind
dotnet run --project src/MatryoshkaMind
# → http://localhost:5218 (development); the installed service uses 5217
```

Everything is configured in the app (**Settings**), not in config files. State lives in `%LOCALAPPDATA%\MatryoshkaMind` (a development run uses `MatryoshkaMind.Dev`; override with `MM_DATA_DIR` / `MM_PORT`).

To run it as a Windows service that starts with Windows, see [scripts/service/README.md](scripts/service/README.md). To reach it from your phone through a Cloudflare Tunnel, behind a password, see [Remote access](scripts/service/README.md#remote-access).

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

<details>
<summary><b>Cards, keyboard, modes and more</b></summary>

**Modes are data.** In Settings → Highlight modes, each mode is a guidance snippet for the unpacker plus a name, glyph, description and key. Edit the built-ins (with reset), add your own (they work with keys, chords and every card's ＋ menu), reorder them, or disable them. Any key can be a binding, not just modifiers, and held bindings combine (Shift+Alt = illustrated example). A chord beats its parts.

**Cards** have tabs (several takes on the same phrase), **＋** for another mode, **?** to type your own question about the phrase, **✓** to mark it understood, **⤢** to zoom in with a breadcrumb trail, and ↻ / ✕.

**Keyboard:** `↑/↓` (or `j/k`) move between cards, `←/→` fold/unfold, `Enter` toggles, `z` zooms, `g` marks understood, `/` focuses the composer. A letter that is also a mode key acts when tapped (on release); held while dragging, it picks the mode.

**Per answer:** **Re-fold** (rewrite the answer weaving in everything you unpacked), **Quiz me** (three understanding checks), **Export** / **Save to library** (Markdown study notes), plus the **Doll map** side panel, which shows every tree with its explored/understood status.

**On a phone:** the sessions list sits behind ☰. Long-press to select a phrase, and a bar along the bottom offers every mode.

</details>

## How it works

<details>
<summary><b>Under the hood</b></summary>

- **Engine.** Every model call is a headless `claude -p --output-format stream-json` run with a replaced system prompt (`Claude/Prompts.cs`), isolated from your Claude Code settings, hooks and MCP servers. The main thread is a real, continuing conversation: each root question resumes a *fork* of the previous turn's saved Claude Code conversation, so documents read and research done stay in context (and in the prompt cache). Each turn's result is kept as its own snapshot, so regenerating or editing a turn forks from the turn before it. When there's no snapshot to continue (first question, older turns, a missing transcript), the earlier turns are replayed as text. Each highlight is an independent, stateless run on the expansion model, run in parallel up to a configurable limit. The root acts as orchestrator: each new question carries a digest of what you unpacked and marked understood under earlier answers, and every expansion knows the drill-down path above it and the other phrases you've already unpacked.
- **Rendering.** Answers are split into insertion points (top-level blocks and individual list items, `Rendering/MarkdownBlocks.cs`); a card is inserted after the block where its highlight ends. Highlights are painted with the CSS Custom Highlight API (`wwwroot/js/mm.js`), so Blazor-rendered markup is never mutated. Illustrations run in sandboxed, CSP-locked iframes.
- **Usage bar.** It mirrors the terminal status line: model · effort · ctx% · cost-weighted tokens (session + this round) · 5h% ↺ · 7d% ↺ · projected weekly burn, read from Claude Code's `rate_limit_event`s.
- **Library.** Configured folders are indexed locally (SQLite FTS5, `Library/`) for .txt/.md/.docx/.doc (and optionally text PDFs), with wildcard exclusions and secret redaction. Claude reaches it through an in-process MCP server (localhost-only, per-launch bearer token): `search_library`, `read_document`, `list_documents`, `library_overview`, and `save_note`, which can only *create* Markdown files in the `MatryoshkaMind` subfolder of the first library folder. Opt-in, budget-capped AI summaries and an editable "About me" profile (draftable from library statistics) improve recall and help MM speak in your terms.
- **Code.** Set a source directory in Settings, and the **Code** page lists the repos under it. Sending one to the chat pins it as a chip: until the chip is closed, each question tells Claude to refer to the relevant files, through read-only MCP tools (`list_code_files`, `search_code`, `read_code_file`, in `Code/`). Each run gets a grant for just the repos pinned to its chat; git-ignored and excluded files are out of reach and likely secrets are masked. Highlights get the same tools while a repo is pinned, and read the code whenever their reply depends on its specifics; with nothing pinned they have no tools.
- **Privacy.** It's localhost-only by default. Your library and code never leave your machine except as passages Claude reads to answer you.

</details>

## Tests

```powershell
dotnet test
```
