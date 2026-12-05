// MatryoshkaMind client runtime.
//
// Design notes
// - Highlights are painted with the CSS Custom Highlight API (no DOM mutation), so Blazor's
//   MarkupString-rendered blocks are never disturbed and offsets stay stable.
// - Offsets are measured in "visible text" of each block body ([data-block]); KaTeX's hidden MathML and
//   illustration iframes are excluded, consistently, both when measuring and when painting.
// - Any held key (not just modifiers) can select a mode; bindings are matched most-specific-first.
window.mm = (() => {
  let dotnet = null;
  let hotkeys = {};
  let modeInfo = {};
  let cancelWindowMs = 6000;
  const held = new Set();
  let tip = null, glossTip = null, toastHost = null;
  let downInPassage = null;
  let lastTrigger = null;
  let clickTimer = null;
  let anchorItems = [];
  let glossary = [];
  let glossaryRx = null;
  let knownOn = true;
  const glossCache = new WeakMap();
  let refreshQueued = false;
  let mentionOpen = false;
  let dragCancelled = false;     // Esc / right-click during a drag
  let askArmed = false;          // one-step: Esc during a drag switched it to "ask your own question"
  let suppressContext = false;   // swallow the context menu after a right-click cancel
  let askBox = null;             // the question box, when open
  let askState = null;           // its state: { info, box, input, dock, expanded, selected, down, chord }
  let pendingNav = null;         // a navigation letter that's also a mode key: acted on at release (see keydown)
  let twoStep = false;           // highlight flow: false = hold keys while releasing, true = choose after release
  const vanishing = new Set();   // anchor ids hidden optimistically while the server catches up

  const MODIFIERS = { Shift: "Shift", Control: "Control", Alt: "Alt", Meta: "Meta" };
  const KEY_LABEL = { Control: "Ctrl", Shift: "Shift", Alt: "Alt", Meta: "Win", Space: "Space" };

  // ------------------------------------------------------------------ utils

  function keyName(e) {
    if (MODIFIERS[e.key]) return MODIFIERS[e.key];
    return e.code || e.key;
  }

  function prettyKey(k) {
    if (KEY_LABEL[k]) return KEY_LABEL[k];
    if (/^Key[A-Z]$/.test(k)) return k.slice(3);
    if (/^Digit\d$/.test(k)) return k.slice(5);
    return k.replace(/^Numpad/, "Num ");
  }

  function prettyBinding(b) {
    return (b || "").split("+").filter(Boolean).map(prettyKey).join(" + ");
  }

  function isEditable(el) {
    return el && (el.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName));
  }

  function textWalker(root) {
    return document.createTreeWalker(root, NodeFilter.SHOW_TEXT, {
      acceptNode(n) {
        const p = n.parentElement;
        if (!p) return NodeFilter.FILTER_REJECT;
        if (p.closest(".katex-mathml, .mm-nosel, iframe, script, style")) return NodeFilter.FILTER_REJECT;
        return NodeFilter.FILTER_ACCEPT;
      },
    });
  }

  function textOf(body) {
    const w = textWalker(body);
    let s = "";
    for (let t = w.nextNode(); t; t = w.nextNode()) s += t.data;
    return s;
  }

  function offsetIn(body, node, offset) {
    if (node.nodeType === Node.TEXT_NODE) {
      const w = textWalker(body);
      let total = 0;
      for (let t = w.nextNode(); t; t = w.nextNode()) {
        if (t === node) return total + offset;
        total += t.data.length;
      }
    }
    // Element container (or a rejected text node): count accepted text strictly before the point.
    const r = document.createRange();
    r.selectNodeContents(body);
    try { r.setEnd(node, offset); } catch { return 0; }
    const w = textWalker(body);
    let total = 0;
    for (let t = w.nextNode(); t; t = w.nextNode()) {
      if (r.comparePoint(t, t.data.length) <= 0) total += t.data.length;
      else break;
    }
    return total;
  }

  function pointAt(body, offset) {
    const w = textWalker(body);
    let total = 0, last = null;
    for (let t = w.nextNode(); t; t = w.nextNode()) {
      if (offset <= total + t.data.length) return [t, Math.max(0, offset - total)];
      total += t.data.length;
      last = t;
    }
    return last ? [last, last.data.length] : null;
  }

  function ownBodies(passageEl) {
    const map = new Map();
    passageEl.querySelectorAll("[data-block]").forEach(b => {
      if (b.closest("[data-passage]") === passageEl) map.set(+b.dataset.block, b);
    });
    return map;
  }

  const WORD = /[\p{L}\p{N}_'’\-]/u;

  // -------------------------------------------------------------- selection

  // A drag that starts or ends in a margin (list-item padding, a bullet, space between paragraphs) gives a range
  // whose ends aren't inside any block's text. Pull such ends in to the first / last block the range covers, in
  // the passage the selection belongs to.
  function clampToBlocks(range) {
    const blockOf = n => (n.nodeType === 1 ? n : n.parentElement)?.closest("[data-block]");
    const sIn = blockOf(range.startContainer), eIn = blockOf(range.endContainer);
    if (sIn && eIn) return range;
    const common = range.commonAncestorContainer.nodeType === 1 ? range.commonAncestorContainer : range.commonAncestorContainer.parentElement;
    const passage = sIn?.closest("[data-passage]") ?? eIn?.closest("[data-passage]") ?? common?.closest("[data-passage]")
      ?? [...document.querySelectorAll("[data-passage]")].find(p => range.intersectsNode(p) && [...ownBodies(p).values()].some(b => range.intersectsNode(b)));
    if (!passage) return range;
    const covered = [...ownBodies(passage).entries()].sort((a, b) => a[0] - b[0]).map(([, b]) => b).filter(b => range.intersectsNode(b));
    if (!covered.length) return range;
    const r = range.cloneRange();
    if (!sIn) r.setStart(covered[0], 0);
    if (!eIn) { const last = covered[covered.length - 1]; r.setEnd(last, last.childNodes.length); }
    return r;
  }

  function describeSelection(range) {
    range = clampToBlocks(range);
    const sBody = (range.startContainer.nodeType === 1 ? range.startContainer : range.startContainer.parentElement)?.closest("[data-block]");
    let eBody = (range.endContainer.nodeType === 1 ? range.endContainer : range.endContainer.parentElement)?.closest("[data-block]");
    if (!sBody || !eBody) return null;
    const passage = sBody.closest("[data-passage]");
    if (!passage || passage !== eBody.closest("[data-passage]")) return null;

    let sb = +sBody.dataset.block, eb = +eBody.dataset.block;
    let so = offsetIn(sBody, range.startContainer, range.startOffset);
    let eo = offsetIn(eBody, range.endContainer, range.endOffset);
    let sText = textOf(sBody), eText = textOf(eBody);

    // If the selection ended at offset 0 of a later block (triple-click etc.), pull it back.
    if (eb > sb && eo === 0) {
      const bodies = ownBodies(passage);
      for (let i = eb - 1; i >= sb; i--) {
        const b = bodies.get(i);
        if (b) { eb = i; eBody = b; eText = textOf(b); eo = eText.length; break; }
      }
    }

    // Snap outward to word boundaries, but only from inside a word: an edge sitting exactly on a boundary (a drag
    // that ends just as the next word begins) mustn't pull in the neighbour. An edge that only catches one letter
    // of a neighbouring word is overshoot too, as long as something else is selected (one word on its own is fine).
    const isW = c => c !== undefined && WORD.test(c);
    const hasWord = s => [...s].some(isW);
    const runAfter = (t, i, max) => { let k = 0; while (i + k < max && isW(t[i + k])) k++; return k; };
    const runBefore = (t, i, min) => { let k = 0; while (i - k > min && isW(t[i - k - 1])) k++; return k; };
    {
      const k = runAfter(sText, so, sb === eb ? eo : sText.length);
      const rest = sb === eb ? sText.slice(so + k, eo) : sText.slice(so + k) + eText.slice(0, eo);
      if (k === 1 && isW(sText[so - 1]) && hasWord(rest)) so += k;
      else if (k > 0) while (so > 0 && isW(sText[so - 1])) so--;
    }
    {
      const k = runBefore(eText, eo, sb === eb ? so : 0);
      const rest = sb === eb ? eText.slice(so, eo - k) : sText.slice(so) + eText.slice(0, eo - k);
      if (k === 1 && isW(eText[eo]) && hasWord(rest)) eo -= k;
      else if (k > 0) while (eo < eText.length && isW(eText[eo])) eo++;
    }
    // …then trim whitespace/punctuation at the edges.
    while (so < sText.length && /[\s.,;:!?)\]}"”’'*·—–-]/u.test(sText[so]) && !(sb === eb && so >= eo)) so++;
    while (eo > 0 && /[\s,;:(\[{"“‘'*·—–-]/u.test(eText[eo - 1]) && !(sb === eb && eo <= so)) eo--;
    // Drop a trailing possessive ("theorem's" -> "theorem").
    if (/['’]s$/i.test(eText.slice(Math.max(0, eo - 2), eo)) && !(sb === eb && eo - 2 <= so)) eo -= 2;
    if (sb === eb && eo <= so) return null;

    let text;
    if (sb === eb) text = sText.slice(so, eo);
    else {
      const bodies = ownBodies(passage);
      const parts = [sText.slice(so)];
      for (let i = sb + 1; i < eb; i++) if (bodies.get(i)) parts.push(textOf(bodies.get(i)));
      parts.push(eText.slice(0, eo));
      text = parts.join("\n");
    }
    text = text.replace(/\s+/g, " ").trim();
    if (!text || text.length > 1500) return null;

    // Context: the surrounding sentence(s), with the phrase marked ⟦like this⟧.
    const before = sText.slice(0, so);
    const after = eText.slice(eo);
    const sentStart = Math.max(before.search(/[^.!?\n]*$/), 0);
    let ctxBefore = before.slice(sentStart);
    if (ctxBefore.length < 60) ctxBefore = before.slice(Math.max(0, before.length - 220));
    const endMatch = after.match(/^[^.!?\n]*[.!?]?/);
    let ctxAfter = endMatch ? endMatch[0] : "";
    if (ctxAfter.length < 40) ctxAfter = after.slice(0, 200);
    const context = (ctxBefore.slice(-400) + "⟦" + text + "⟧" + ctxAfter.slice(0, 400)).replace(/\s+/g, " ").trim();

    const bodies2 = ownBodies(passage);
    const sp = pointAt(bodies2.get(sb), so), ep = pointAt(bodies2.get(eb), eo);
    let snapped = null;
    if (sp && ep) {
      snapped = document.createRange();
      try { snapped.setStart(sp[0], sp[1]); snapped.setEnd(ep[0], ep[1]); } catch { snapped = null; }
    }
    return {
      info: { passageId: passage.dataset.passage, text, context, startBlock: sb, startOffset: so, endBlock: eb, endOffset: eo },
      range: snapped,
    };
  }

  function paintPreview(range) {
    if (!supportsHighlights()) return;
    if (range) CSS.highlights.set("mm-preview", new Highlight(range));
    else CSS.highlights.delete("mm-preview");
  }

  function endDragVisuals() {
    document.body.classList.remove("mm-dragging");
    hideTip();
  }

  function cancelDrag() {
    dragCancelled = true;
    window.getSelection()?.removeAllRanges();
    paintPreview(null);
    endDragVisuals();
    toast("Highlight cancelled");
  }

  function bindingKeys(b) {
    return (b || "").split("+").map(s => s.trim()).filter(Boolean);
  }

  function isModeKey(name) {
    return Object.values(hotkeys).some(b => bindingKeys(b).includes(name));
  }

  function isEnter(name) { return name === "Enter" || name === "NumpadEnter"; }

  // Held keys from keydown tracking, plus the modifier flags on the mouse event itself
  // (covers keys pressed before the window had focus).
  function heldKeys(ev) {
    const keysHeld = new Set(held);
    if (ev) {
      if (ev.ctrlKey) keysHeld.add("Control");
      if (ev.shiftKey) keysHeld.add("Shift");
      if (ev.altKey) keysHeld.add("Alt");
      if (ev.metaKey) keysHeld.add("Meta");
    }
    return keysHeld;
  }

  // The modes a set of keys selects: every binding whose keys are all in the set...
  function modesFor(keysHeld) {
    const matches = [];
    for (const [mode, binding] of Object.entries(hotkeys)) {
      const keys = bindingKeys(binding);
      if (keys.length && keys.every(k => keysHeld.has(k))) matches.push({ mode, keys });
    }
    // ...except that a chord supersedes its subsets (Ctrl+Shift → Restate, not Brief + Picture).
    return matches
      .filter(m => !matches.some(o => o !== m && o.keys.length > m.keys.length && m.keys.every(k => o.keys.includes(k))))
      .map(m => m.mode);
  }

  function activeModes(ev) { return modesFor(heldKeys(ev)); }

  // ------------------------------------------------------------- tooltips

  function esc(s) {
    return String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
  }

  function modeLabel(m) { return modeInfo[m]?.label ?? m; }

  function ensureTip() {
    if (tip) return tip;
    tip = document.createElement("div");
    tip.className = "mm-cursor-tip";
    document.body.appendChild(tip);
    return tip;
  }

  // Every key-bound mode, one row each: hotkey · icon · name · description. Rows whose binding the keys
  // select are lit ("press"); rows the keys only partly cover are tinted ("part"); toggled-on rows are "sel".
  function modeTable(keys, selected) {
    const active = new Set(modesFor(keys));
    const rows = Object.entries(hotkeys).map(([m, b]) => {
      const ks = bindingKeys(b);
      const cls = [
        selected?.has(m) ? "sel" : "",
        active.has(m) ? "press" : ks.some(k => keys.has(k)) ? "part" : "",
      ].filter(Boolean).join(" ");
      return `<tr data-mode="${esc(m)}" class="${cls}">`
        + `<td class="k">${ks.map(k => `<kbd>${esc(prettyKey(k))}</kbd>`).join("<i>+</i>")}</td>`
        + `<td class="g">${esc(modeInfo[m]?.glyph ?? "✦")}</td>`
        + `<td class="n">${esc(modeLabel(m))}</td>`
        + `<td class="d">${esc(modeInfo[m]?.desc ?? "")}</td></tr>`;
    }).join("");
    return rows || canAsk() ? `<table class="mm-tip-table">${rows}${askRow(false)}</table>` : "";
  }

  // Ask isn't a key-bound mode: one-step's Esc while highlighting switches to typing your own question.
  function askRow(lit) {
    if (!canAsk()) return "";
    const a = modeInfo.ask;
    return `<tr data-ask="1" class="ask ${lit ? "press" : ""}"><td class="k"><kbd>Esc</kbd></td>`
      + `<td class="g">${esc(a.glyph ?? "?")}</td><td class="n">${esc(a.label ?? "Ask")}</td><td class="d">${esc(a.desc ?? "")}</td></tr>`;
  }

  // Beside the cursor, flipped/clamped so the whole (possibly tall) table stays on screen.
  function placeTip(t, x, y) {
    const w = t.offsetWidth, h = t.offsetHeight;
    let left = x + 18;
    if (left + w > window.innerWidth - 8) left = Math.max(8, x - 18 - w);
    let top = y + 20;
    if (top + h > window.innerHeight - 8) top = Math.max(8, window.innerHeight - 8 - h);
    t.style.left = left + "px";
    t.style.top = top + "px";
    t.classList.add("on");
  }

  // One-step: the table follows the cursor while dragging, lighting the modes the held keys pick.
  function showModeTip(x, y, ev) {
    if (twoStep) return;
    const sel = window.getSelection();
    const hasSel = sel && !sel.isCollapsed;
    if (askArmed) {
      const t = ensureTip();
      t.innerHTML = `<table class="mm-tip-table">${askRow(true)}</table>`
        + `<div class="mm-tip-foot">release, then type your question · <kbd>Esc</kbd> cancel</div>`;
      placeTip(t, x, y);
      return;
    }
    const keys = heldKeys(ev);
    const modes = modesFor(keys);
    if (!hasSel && modes.length === 0) { hideTip(); return; }
    const t = ensureTip();
    const foot = modes.length
      ? `release to unpack · <b>${esc(modes.map(modeLabel).join(" + "))}</b>`
      : "release to explain simply · hold keys to add modes";
    t.innerHTML = modeTable(keys, null) + `<div class="mm-tip-foot">${foot}</div>`;
    placeTip(t, x, y);
  }

  function hideTip() { tip?.classList.remove("on"); }

  // ------------------------------------------------------ the question box
  // After a highlight is released (two-step; one-step after Esc) a box opens with the cursor in it, for the user's
  // own question. Two-step docks a thin strip of modes above it: holding Ctrl expands that to every mode, keys
  // (or clicks) toggle modes on and off, and releasing Ctrl unpacks with the ones on (plus any question typed).
  // Enter asks the question (on an empty box: explain simply), Esc cancels, clicking elsewhere cancels.

  // Ctrl + these belong to the browser (close tab, new tab, new window, switch tab): a page can't stop them.
  const BROWSER_CTRL = new Set(["KeyW", "KeyT", "KeyN", "Tab"]);

  function nonCtrl(binding) { return bindingKeys(binding).filter(k => k !== "Control"); }

  // The modes a chord pressed while Ctrl is held selects. A binding of Ctrl alone can't be keyed here.
  function modesWithCtrl(chord) {
    return modesFor(new Set([...chord, "Control"])).filter(m => nonCtrl(hotkeys[m]).length > 0);
  }

  function isCtrlModeKey(name) {
    return !BROWSER_CTRL.has(name) && Object.values(hotkeys).some(b => nonCtrl(b).includes(name));
  }

  // Whether a mode can be toggled from the keyboard in the dock (otherwise: click it).
  function ctrlKeyable(m) {
    const ks = nonCtrl(hotkeys[m]);
    if (!ks.length || ks.some(k => BROWSER_CTRL.has(k))) return false;
    return modesWithCtrl(new Set(ks)).includes(m);
  }

  function dockModes() { return Object.keys(modeInfo).filter(m => m !== "ask"); }
  function canAsk() { return "ask" in modeInfo; } // modeInfo holds the enabled modes

  function dockKeyCell(m) {
    if (ctrlKeyable(m)) return nonCtrl(hotkeys[m]).map(k => `<kbd>${esc(prettyKey(k))}</kbd>`).join("<i>+</i>");
    const ks = nonCtrl(hotkeys[m]);
    if (ks.some(k => BROWSER_CTRL.has(k)))
      return `<span class="x" title="The browser owns Ctrl+${esc(ks.map(prettyKey).join("+"))} — click this mode instead, or rebind it in Settings">click</span>`;
    return `<span class="x" title="No key that works with Ctrl — click it">click</span>`;
  }

  function renderDock() {
    const st = askState;
    if (!st?.dock) return;
    const dock = st.dock, modes = dockModes();
    dock.hidden = modes.length === 0;
    if (!modes.length) return;
    if (!st.expanded) {
      const few = modes.slice(0, 4);
      dock.classList.remove("open");
      dock.innerHTML = `<span class="lead">hold <kbd>Ctrl</kbd> for modes</span>`
        + few.map(m => `<button type="button" data-mode="${esc(m)}" title="${esc(modeInfo[m]?.desc ?? "")}">`
          + `${ctrlKeyable(m) ? `<kbd>${esc(nonCtrl(hotkeys[m]).map(prettyKey).join("+"))}</kbd>` : `<span class="g">${esc(modeInfo[m]?.glyph ?? "✦")}</span>`}`
          + `${esc(modeLabel(m))}</button>`).join("")
        + `<span class="more"></span>`;
      // Only whole chips: drop from the end until the strip fits, counting the rest as "+N".
      const more = dock.querySelector(".more");
      const chips = [...dock.querySelectorAll("button")];
      let hidden = modes.length - chips.length;
      const fit = () => { more.textContent = hidden ? `+${hidden}` : ""; return dock.scrollWidth <= dock.clientWidth; };
      while (!fit() && chips.length) { chips.pop().remove(); hidden++; }
    } else {
      const pressed = new Set(modesWithCtrl(st.chord));
      const rows = modes.map(m => {
        const cls = [st.selected.has(m) ? "sel" : "", pressed.has(m) ? "press" : ""].filter(Boolean).join(" ");
        return `<tr data-mode="${esc(m)}" class="${cls}"><td class="k">${dockKeyCell(m)}</td>`
          + `<td class="g">${esc(modeInfo[m]?.glyph ?? "✦")}</td><td class="n">${esc(modeLabel(m))}</td>`
          + `<td class="d">${esc(modeInfo[m]?.desc ?? "")}</td></tr>`;
      }).join("");
      const on = modes.filter(m => st.selected.has(m));
      const typed = st.input.value.trim() ? " + your question" : "";
      const foot = on.length
        ? `release <kbd>Ctrl</kbd> to unpack · <b>${esc(on.map(modeLabel).join(" + "))}${typed}</b>`
        : `tap a key or click to toggle · release <kbd>Ctrl</kbd> to unpack with them`;
      dock.classList.add("open");
      dock.innerHTML = `<table class="mm-tip-table">${rows}</table><div class="mm-tip-foot">${foot}</div>`;
    }
    // Docked above the box; flipped below it when there isn't room above, and kept inside the window.
    dock.classList.remove("below");
    dock.style.left = "";
    if (st.box.getBoundingClientRect().top - dock.offsetHeight - 6 < 8) dock.classList.add("below");
    if (st.expanded) {
      const over = dock.getBoundingClientRect().right - (window.innerWidth - 8);
      if (over > 0) dock.style.left = (-1 - over) + "px";
    }
  }

  function toggleAskMode(m) {
    if (askState.selected.has(m)) askState.selected.delete(m);
    else askState.selected.add(m);
  }

  function collapseDock() {
    if (!askState?.dock) return;
    askState.expanded = false;
    askState.down.clear();
    askState.chord.clear();
    askState.selected.clear();
    renderDock();
  }

  // Window-level (capture) keys while the box is open; the textarea's own handler does Enter / Esc / copy.
  function askKeyDown(e) {
    const st = askState;
    if (!st?.dock) return;
    if (e.key === "Control") {
      if (!st.expanded && !e.repeat) {
        st.expanded = true;
        st.down.clear(); st.chord.clear(); st.selected.clear();
        renderDock();
      }
      return;
    }
    if (!st.expanded || !e.ctrlKey) return;
    const name = keyName(e);
    // A key that picks a mode doesn't do its usual Ctrl+key thing (select all, paste…); other keys still do.
    if (!isCtrlModeKey(name)) return;
    e.preventDefault();
    if (e.repeat || st.down.has(name)) return;
    st.down.add(name);
    st.chord.add(name);
    renderDock();
  }

  function askKeyUp(e) {
    const st = askState;
    if (!st?.dock) return;
    const name = keyName(e);
    if (st.down.delete(name)) {
      e.preventDefault();
      if (st.down.size === 0) {
        // The whole chord is up: that's one full press, so toggle what it selects.
        for (const m of modesWithCtrl(st.chord)) toggleAskMode(m);
        st.chord.clear();
      }
      renderDock();
      return;
    }
    if (e.key === "Control" && st.expanded) {
      // A chord still half-held when Ctrl comes up counts as pressed.
      if (st.down.size) for (const m of modesWithCtrl(st.chord)) toggleAskMode(m);
      const on = dockModes().filter(m => st.selected.has(m));
      if (on.length) { submitAsk(on); return; }
      collapseDock();
    }
  }

  async function submitAsk(modes) {
    const { info, input } = askState;
    const q = input.value.trim() || null;
    closeAsk(false);
    await sendHighlight(info, modes, q);
  }

  let lastMouse = { x: 0, y: 0 };

  function toast(msg, kind) {
    if (!toastHost) {
      toastHost = document.createElement("div");
      toastHost.className = "mm-toasts";
      document.body.appendChild(toastHost);
    }
    const el = document.createElement("div");
    el.className = "mm-toast " + (kind || "");
    el.textContent = msg;
    toastHost.appendChild(el);
    setTimeout(() => el.classList.add("out"), 2600);
    setTimeout(() => el.remove(), 3200);
  }

  // ---------------------------------------------------------- highlights

  function supportsHighlights() { return typeof CSS !== "undefined" && CSS.highlights && typeof Highlight !== "undefined"; }

  function refresh() {
    if (refreshQueued) return;
    refreshQueued = true;
    requestAnimationFrame(() => {
      refreshQueued = false;
      enhance();
      paintAnchors();
      paintGlossary();
    });
  }

  function paintAnchors() {
    if (!supportsHighlights()) return;
    anchorItems = [];
    const groups = {};
    document.querySelectorAll("[data-passage][data-anchors]").forEach(pEl => {
      let anchors;
      try { anchors = JSON.parse(pEl.dataset.anchors || "[]"); } catch { anchors = []; }
      if (!anchors.length) return;
      const bodies = ownBodies(pEl);
      for (const a of anchors) {
        if (vanishing.has(a.id)) continue;
        const sBody = bodies.get(a.sb), eBody = bodies.get(a.eb);
        if (!sBody || !eBody) continue;
        const s = pointAt(sBody, a.so), e = pointAt(eBody, a.eo);
        if (!s || !e) continue;
        const r = document.createRange();
        try { r.setStart(s[0], s[1]); r.setEnd(e[0], e[1]); } catch { continue; }
        const tint = ((a.d - 1) % 6) + 1;
        const name = `mm-${a.c ? "c" : "a"}${tint}`;
        (groups[name] ??= []).push(r);
        if (a.u) (groups["mm-understood"] ??= []).push(r);
        anchorItems.push({ id: a.id, range: r, bodies: new Set([sBody, eBody]), multi: a.sb !== a.eb, lit: `mm-h${tint}` });
      }
    });
    for (const k of [...CSS.highlights.keys()]) if (/^mm-(a|c)\d$|^mm-understood$/.test(k)) CSS.highlights.delete(k);
    for (const [k, ranges] of Object.entries(groups)) CSS.highlights.set(k, new Highlight(...ranges));
    paintLit();
  }

  // Highlights are underlined at rest; hovering a card's question tints the passage it was asked about.
  let litAnchor = null;
  function paintLit() {
    if (!supportsHighlights()) return;
    for (const k of [...CSS.highlights.keys()]) if (/^mm-h\d$/.test(k)) CSS.highlights.delete(k);
    const it = litAnchor && anchorItems.find(a => a.id === litAnchor);
    if (it) CSS.highlights.set(it.lit, new Highlight(it.range));
  }

  function setGlossary(terms, enabled) {
    glossary = terms || [];
    knownOn = enabled !== false;
    const keys = glossary.map(t => t.term).filter(t => t && t.length >= 3)
      .sort((a, b) => b.length - a.length)
      .map(t => t.replace(/[.*+?^${}()|[\]\\]/g, "\\$&").replace(/\s+/g, "\\s+"));
    glossaryRx = keys.length ? new RegExp(`(?<![\\p{L}\\p{N}])(?:${keys.join("|")})(?![\\p{L}\\p{N}])`, "giu") : null;
    // invalidate caches by bumping a version
    glossVersion++;
    refresh();
  }
  let glossVersion = 0;

  function paintGlossary() {
    if (!supportsHighlights()) return;
    const ranges = [];
    const items = [];
    if (knownOn && glossaryRx) {
      document.querySelectorAll("[data-block]").forEach(body => {
        const text = textOf(body);
        let cached = glossCache.get(body);
        if (!cached || cached.text !== text || cached.v !== glossVersion) {
          cached = { text, v: glossVersion, items: [] };
          glossaryRx.lastIndex = 0;
          let m;
          while ((m = glossaryRx.exec(text))) {
            const s = pointAt(body, m.index), e = pointAt(body, m.index + m[0].length);
            if (!s || !e) continue;
            const r = document.createRange();
            try { r.setStart(s[0], s[1]); r.setEnd(e[0], e[1]); } catch { continue; }
            const key = m[0].toLowerCase().replace(/\s+/g, " ");
            const term = glossary.find(t => t.key === key) || glossary.find(t => t.term.toLowerCase() === key);
            if (term) cached.items.push({ range: r, term, body });
          }
          glossCache.set(body, cached);
        }
        for (const it of cached.items) { ranges.push(it.range); items.push(it); }
      });
    }
    knownItems = items;
    if (ranges.length) CSS.highlights.set("mm-known", new Highlight(...ranges));
    else CSS.highlights.delete("mm-known");
  }
  let knownItems = [];

  function hitTest(x, y, items, body) {
    for (const it of items) {
      if (body && it.bodies && !it.multi && !it.bodies.has(body)) continue;
      if (body && it.body && it.body !== body) continue;
      for (const rc of it.range.getClientRects())
        if (x >= rc.left - 1 && x <= rc.right + 1 && y >= rc.top - 1 && y <= rc.bottom + 1) return it;
    }
    return null;
  }

  // ---------------------------------------------------------- enhancement

  function enhance() {
    if (window.katex) {
      document.querySelectorAll(".mm-passage .math:not([data-mm])").forEach(el => {
        el.dataset.mm = "1";
        const display = el.tagName === "DIV";
        let tex = el.textContent.trim();
        tex = tex.replace(/^\\\(|\\\)$/g, "").replace(/^\\\[|\\\]$/g, "").replace(/^\$\$?|\$\$?$/g, "");
        try { katex.render(tex, el, { displayMode: display, throwOnError: false }); } catch { }
      });
    }
    if (window.hljs) {
      if (!hljs.getLanguage("razor")) {
        // No grammar of their own: coloured as the nearest thing (Razor's C# parts stay plain).
        hljs.registerAliases(["razor", "cshtml", "xaml", "csproj", "slnx"], { languageName: "xml" });
        hljs.registerAliases(["jsonc"], { languageName: "json" });
      }
      document.querySelectorAll(".mm-passage pre code:not([data-mm])").forEach(el => {
        el.dataset.mm = "1";
        try { hljs.highlightElement(el); } catch { }
      });
    }
  }

  // --------------------------------------------------------- keyboard nav

  function navItems() {
    return [...document.querySelectorAll(".mm-nav")].filter(el => el.offsetParent !== null);
  }

  function focusNav(el) {
    if (!el) return;
    el.focus({ preventScroll: true });
    el.scrollIntoView({ block: "nearest", behavior: "smooth" });
  }

  function act(el, name) {
    if (!el) return;
    if (el.dataset.act === name) { el.click(); return; }
    const card = el.closest(".mm-card");
    const btn = el.querySelector(`[data-act="${name}"]`) || card?.querySelector(`:scope > .mm-card-head [data-act="${name}"]`);
    btn?.click();
  }

  function refocus(selector) {
    let tries = 0;
    const tick = () => {
      const el = document.querySelector(selector);
      if (el) focusNav(el);
      else if (tries++ < 20) setTimeout(tick, 40);
    };
    setTimeout(tick, 40);
  }

  function unfoldChip(chip) {
    const id = chip.dataset.anchor;
    act(chip, "toggle");
    refocus(`.mm-card-head[data-anchor="${id}"]`);
  }

  function handleNavKey(e) {
    const items = navItems();
    const cur = document.activeElement?.closest?.(".mm-nav");
    const idx = cur ? items.indexOf(cur) : -1;
    switch (e.key) {
      case "ArrowDown":
      case "j":
        focusNav(items[Math.min(items.length - 1, idx + 1)] ?? items[0]); return true;
      case "ArrowUp":
      case "k":
        focusNav(items[Math.max(0, idx - 1)] ?? items[items.length - 1]); return true;
      case "ArrowLeft":
      case "h":
        if (!cur) return false;
        if (cur.classList.contains("mm-card-head")) { const id = cur.dataset.anchor; act(cur, "toggle"); refocus(`.mm-chip[data-anchor="${id}"]`); return true; }
        if (cur.classList.contains("mm-chip")) { focusNav(cur.parentElement?.closest(".mm-card")?.querySelector(":scope > .mm-card-head")); return true; }
        focusNav(cur.closest(".mm-card")?.parentElement?.closest(".mm-card")?.querySelector(":scope > .mm-card-head")); return true;
      case "ArrowRight":
      case "l":
        if (!cur) return false;
        if (cur.classList.contains("mm-chip")) { unfoldChip(cur); return true; }
        focusNav(cur.closest(".mm-card")?.querySelector(".mm-card-body .mm-nav")); return true;
      case "Enter":
        if (!cur) return false;
        if (cur.classList.contains("mm-chip")) { unfoldChip(cur); return true; }
        // Folding a card replaces it with a chip: keep focus on that chip.
        { const id = cur.dataset.anchor; act(cur, "toggle"); refocus(`.mm-chip[data-anchor="${id}"]`); }
        return true;
      case "z": if (!cur) return false; act(cur, "zoom"); return true;
      case "g": if (!cur) return false; act(cur, "got"); return true;
      case "/": document.querySelector(".mm-composer textarea")?.focus(); return true;
    }
    return false;
  }

  // ---------------------------------------------------------------- touch
  // Phones and tablets select with a long press and drag handles: there's no mouse-up ending a drag and no key to
  // hold. So when a touch selection settles inside an answer, a bar along the bottom offers the modes as buttons.
  // It keeps the phrase it was opened for: tapping the bar may clear the page's selection before the tap lands.

  let lastPointer = "mouse";
  let touchBar = null, touchInfo = null, touchTimer = null, touchBusy = false;

  function initTouch() {
    document.addEventListener("pointerdown", e => {
      lastPointer = e.pointerType;
      if (touchBar?.contains(e.target)) { touchBusy = true; return; }
      if (touchBar) hideTouchBar();
    }, true);
    document.addEventListener("pointerup", () => { setTimeout(() => { touchBusy = false; }, 0); }, true);
    document.addEventListener("pointercancel", () => { touchBusy = false; }, true);
    document.addEventListener("selectionchange", () => {
      if (lastPointer !== "touch" || askBox) return;
      clearTimeout(touchTimer);
      touchTimer = setTimeout(updateTouchBar, 300);
    });
  }

  function updateTouchBar() {
    if (touchBusy || askBox) return;
    const sel = window.getSelection();
    if (!sel || !sel.rangeCount || sel.isCollapsed) { if (touchBar) hideTouchBar(); return; }
    const d = describeSelection(sel.getRangeAt(0));
    if (!d) { if (touchBar) hideTouchBar(); return; }
    touchInfo = d.info;
    paintPreview(d.range);
    showTouchBar();
  }

  function showTouchBar() {
    if (!touchBar) {
      touchBar = document.createElement("div");
      touchBar.className = "mm-touchbar";
      touchBar.addEventListener("click", touchBarClick);
      document.body.appendChild(touchBar);
    }
    const phrase = touchInfo.text.length > 48 ? touchInfo.text.slice(0, 48) + "…" : touchInfo.text;
    const chip = m => `<button data-mode="${esc(m)}" title="${esc(modeInfo[m]?.desc ?? "")}"><span class="g">${esc(modeInfo[m]?.glyph ?? "")}</span>${esc(modeLabel(m))}</button>`;
    touchBar.innerHTML =
      `<div class="mm-touchbar-head"><span>Unpack <b></b></span><button data-act="close" aria-label="Close">✕</button></div>`
      + `<div class="mm-touchbar-modes"><button data-act="simple" class="main">Explain simply</button>`
      + (canAsk() ? `<button data-act="ask" class="main">Ask…</button>` : "")
      + dockModes().map(chip).join("") + `</div>`;
    touchBar.querySelector("b").textContent = "“" + phrase + "”";
    touchBar.classList.add("on");
  }

  function hideTouchBar() {
    touchBar?.classList.remove("on");
    touchInfo = null;
    paintPreview(null);
  }

  async function touchBarClick(e) {
    const btn = e.target.closest?.("button");
    const info = touchInfo;
    if (!btn || !info) return;
    touchBusy = false;
    hideTouchBar();
    window.getSelection()?.removeAllRanges();
    if (btn.dataset.act === "close") return;
    if (btn.dataset.act === "ask") {
      paintPreview(null);
      openAsk(info, 12, 40, false);
      return;
    }
    await sendHighlight(info, btn.dataset.mode ? [btn.dataset.mode] : [], null);
  }

  // ---------------------------------------------------------------- init

  function init(ref, keys, info, cancelSeconds, twoStepFlow) {
    dotnet = ref;
    configure(keys, info, cancelSeconds, twoStepFlow);
    if (window.__mmInit) return;
    window.__mmInit = true;

    window.addEventListener("keydown", e => {
      held.add(keyName(e));
      if (askBox) { askKeyDown(e); return; } // the rest is the box's own handlers
      if (e.key === "Escape" && downInPassage && !dragCancelled && !window.getSelection()?.isCollapsed) {
        e.preventDefault(); e.stopPropagation();
        // One-step: the first Esc switches this highlight to asking your own question; the second cancels it.
        // (Two-step shows nothing during the drag, so Esc just cancels; its question box opens after release.)
        if (!twoStep && !askArmed && canAsk()) { askArmed = true; showModeTip(lastMouse.x, lastMouse.y); }
        else cancelDrag();
        return;
      }
      if (downInPassage && !dragCancelled) showModeTip(lastMouse.x, lastMouse.y);
      // Stop a lone Alt from focusing the browser menu when Alt is used as a highlight key.
      if (e.key === "Alt" && !isEditable(e.target)) e.preventDefault();

      const recent = lastTrigger && Date.now() - lastTrigger.time < cancelWindowMs;
      if (e.key === "Escape") {
        if (recent) { cancelRecent(false); e.preventDefault(); return; }
        dotnet?.invokeMethodAsync("OnEscape");
        return;
      }
      if ((e.ctrlKey || e.metaKey) && e.code === "KeyC" && recent && window.getSelection()?.isCollapsed && !isEditable(e.target)) {
        cancelRecent(true); e.preventDefault(); return;
      }
      if (!isEditable(e.target) && !e.ctrlKey && !e.metaKey && !e.altKey && !downInPassage) {
        // A key that's also bound to a highlight mode (e.g. Z = Big picture) can't act on press: the user may be
        // about to hold it while dragging. So its navigation runs at release, unless a highlight began meanwhile.
        if (isModeKey(keyName(e))) {
          if (!e.repeat) pendingNav = { name: keyName(e), key: e.key };
          return;
        }
        if (handleNavKey(e)) e.preventDefault();
      }
    }, true);

    window.addEventListener("keyup", e => {
      held.delete(keyName(e));
      if (askBox) { askKeyUp(e); unlockAskWhenTypingKeysUp(); return; }
      if (pendingNav && pendingNav.name === keyName(e)) {
        const nav = pendingNav;
        pendingNav = null;
        if (!isEditable(e.target) && !downInPassage) handleNavKey({ key: nav.key });
      }
      if (e.key === "Alt" && !isEditable(e.target)) e.preventDefault();
      if (downInPassage) showModeTip(lastMouse.x, lastMouse.y);
    }, true);

    window.addEventListener("blur", () => {
      held.clear();
      // Keys released while the window was away never send keyup: drop the half-pressed chord.
      collapseDock();
      hideTip();
    });

    document.addEventListener("mousedown", e => {
      if (askBox && !askBox.contains(e.target)) closeAsk(false);
      if (e.button === 2 && downInPassage && (e.buttons & 1)) {
        e.preventDefault();
        suppressContext = true;
        if (!dragCancelled) cancelDrag();
        return;
      }
      if (e.button !== 0) return;
      dragCancelled = false;
      askArmed = false;
      const body = e.target.closest?.("[data-block]");
      // A highlight may start in a passage's margins too (list padding, bullets, between paragraphs), just not
      // on its controls.
      downInPassage = body ? body.closest("[data-passage]")
        : e.target.closest?.("button, a, input, textarea, select, iframe, .mm-card-head, .mm-tabs") ? null
        : e.target.closest?.("[data-passage]") ?? null;
      if (downInPassage) pendingNav = null; // the held letter is choosing a mode, not navigating
      // Shift is a highlight key: don't let Shift+press extend some stale selection.
      if (downInPassage && e.shiftKey) window.getSelection()?.removeAllRanges();
    });

    document.addEventListener("mouseover", e => {
      const id = e.target.closest?.("[data-q-anchor]")?.dataset.qAnchor ?? null;
      if (id !== litAnchor) { litAnchor = id; paintLit(); }
    });

    document.addEventListener("contextmenu", e => {
      if (suppressContext) { e.preventDefault(); suppressContext = false; }
    }, true);

    document.addEventListener("mousemove", e => {
      lastMouse = { x: e.clientX, y: e.clientY };
      lookAtCursor();
      if (downInPassage && (e.buttons & 1)) {
        if (dragCancelled) { window.getSelection()?.removeAllRanges(); return; }
        // Live preview of exactly what will be unpacked: whole words only.
        const sel = window.getSelection();
        if (sel && sel.rangeCount && !sel.isCollapsed) {
          document.body.classList.add("mm-dragging");
          paintPreview(describeSelection(sel.getRangeAt(0))?.range ?? null);
        } else {
          paintPreview(null);
        }
        showModeTip(e.clientX, e.clientY, e);
        return;
      }
      hover(e);
    });

    document.addEventListener("mouseup", async e => {
      if (e.button !== 0) return;
      if (askBox?.contains(e.target)) return; // a click inside the question box isn't the end of a highlight
      endDragVisuals();
      const started = downInPassage;
      downInPassage = null;
      const asking = askArmed;
      askArmed = false;
      if (dragCancelled) {
        dragCancelled = false;
        window.getSelection()?.removeAllRanges();
        paintPreview(null);
        return;
      }
      if (!started) { paintPreview(null); return; }
      const sel = window.getSelection();
      // A tap (touch makes a mouse-up of it) never sends a highlight: touch selections go through the touch bar.
      if (lastPointer === "touch" && sel && !sel.isCollapsed) return;
      if (!sel || sel.rangeCount === 0 || sel.isCollapsed) {
        const hit = hitTest(e.clientX, e.clientY, anchorItems, e.target.closest?.("[data-block]"));
        if (hit) {
          clearTimeout(clickTimer);
          clickTimer = setTimeout(() => dotnet?.invokeMethodAsync("OnMarkClick", hit.id), 220);
        }
        return;
      }
      clearTimeout(clickTimer);
      const d = describeSelection(sel.getRangeAt(0));
      if (!d) { paintPreview(null); return; }
      sel.removeAllRanges();
      if (twoStep || asking) {
        paintPreview(d.range); // keep the phrase lit while the user types
        openAsk(d.info, e.clientX, e.clientY, twoStep);
        return;
      }
      const modes = activeModes(e);
      paintPreview(null);
      await sendHighlight(d.info, modes, null);
    });

    document.addEventListener("click", e => {
      const got = e.target.closest?.('[data-act="got"]');
      if (got && !got.classList.contains("on")) petalBurst(got); // marking understood, not unmarking
      const doc = e.target.closest?.("a.mm-doc");
      if (doc) {
        e.preventDefault();
        dotnet?.invokeMethodAsync("OnDocClick", +doc.dataset.doc);
      }
    });

    initTouch();

    window.addEventListener("message", e => {
      const d = e.data;
      if (!d || typeof d.mmFrame !== "string") return;
      document.querySelectorAll(`iframe[data-frame="${d.mmFrame}"]`).forEach(f => {
        const h = Math.max(40, Math.min(1600, d.h | 0));
        f.style.height = h + "px";
      });
    });
  }

  function configure(keys, info, cancelSeconds, twoStepFlow) {
    hotkeys = keys || {};
    modeInfo = info || {};
    if (cancelSeconds) cancelWindowMs = cancelSeconds * 1000;
    twoStep = !!twoStepFlow;
    if (askState?.dock) {
      for (const m of [...askState.selected]) if (!(m in modeInfo)) askState.selected.delete(m);
      renderDock();
    }
  }

  // Scrolls so `el` sits at the top of the conversation. Animated by hand rather than with a smooth
  // scrollIntoView, which Chrome abandons part-way when the layout shifts under it (an answer starting to stream
  // in, marks repainting): this re-aims every frame. The user scrolling or pressing a key takes over.
  function glideToTop(el, margin = 14) {
    const sc = el.closest(".mm-scroll");
    if (!sc) { el.scrollIntoView({ block: "start" }); return; }
    const t0 = performance.now(), dur = calm() ? 0 : 450, from = sc.scrollTop;
    let stopped = false;
    const stop = () => { stopped = true; };
    sc.addEventListener("wheel", stop, { passive: true });
    sc.addEventListener("touchstart", stop, { passive: true });
    window.addEventListener("keydown", stop);
    const prevBehavior = sc.style.scrollBehavior;
    sc.style.scrollBehavior = "auto"; // the stylesheet's smooth scrolling would fight each step
    const done = () => {
      sc.style.scrollBehavior = prevBehavior;
      sc.removeEventListener("wheel", stop);
      sc.removeEventListener("touchstart", stop);
      window.removeEventListener("keydown", stop);
    };
    const step = now => {
      if (stopped || !el.isConnected) return done();
      const max = sc.scrollHeight - sc.clientHeight;
      const target = Math.max(0, Math.min(max, sc.scrollTop + el.getBoundingClientRect().top - sc.getBoundingClientRect().top - margin));
      const p = dur ? Math.min(1, (now - t0) / dur) : 1;
      sc.scrollTop = from + (target - from) * (1 - Math.pow(1 - p, 3));
      if (p < 1) requestAnimationFrame(step); else done();
    };
    requestAnimationFrame(step);
  }

  async function sendHighlight(info, modes, askText) {
    try {
      const res = await dotnet.invokeMethodAsync("OnHighlight", { ...info, modes, askText });
      if (res && res.started) lastTrigger = { passageId: res.passageId, anchorId: res.anchorId, newAnchor: res.newAnchor, text: info.text, time: Date.now() };
      // Bring the card the answer goes into to the top of the view, so the answer has room to arrive. The card may
      // not have rendered yet, so look for it a few times.
      if (res) {
        let tries = 0;
        const go = () => {
          const el = document.querySelector(`.mm-card[data-anchor="${res.anchorId}"]`);
          if (el) glideToTop(el);
          else if (++tries < 25) setTimeout(go, 80);
        };
        setTimeout(go, 80);
      }
    } catch (err) { console.error(err); }
  }

  function openAsk(info, x, y, docked) {
    closeAsk(false);
    const box = document.createElement("div");
    box.className = "mm-askpop" + (docked ? " docked" : "");
    box.innerHTML = (docked ? `<div class="mm-ask-dock"></div>` : `<div class="k">Ask about <b></b></div>`)
      + `<textarea rows="1" maxlength="4000" placeholder="${docked ? "Ask about this…" : "Your question…"}"></textarea>`
      + `<div class="h"><kbd>Enter</kbd> ${docked ? "ask (empty: explain simply)" : "ask"}`
      + ` <kbd>Shift</kbd><kbd>Enter</kbd> new line <kbd>Esc</kbd> cancel</div>`;
    if (!docked) {
      const phrase = info.text.length > 60 ? info.text.slice(0, 60) + "…" : info.text;
      box.querySelector("b").textContent = "“" + phrase + "”";
    }
    document.body.appendChild(box);
    const input = box.querySelector("textarea");
    askBox = box;
    askState = { info, box, input, dock: box.querySelector(".mm-ask-dock"), expanded: false, selected: new Set(), down: new Set(), chord: new Set() };

    box.style.left = Math.max(8, Math.min(x - 30, window.innerWidth - box.offsetWidth - 12)) + "px";
    box.style.top = (y + 18) + "px";
    const keepOnScreen = () => {
      const r = box.getBoundingClientRect();
      if (r.bottom > window.innerHeight - 8) box.style.top = Math.max(8, window.innerHeight - 8 - r.height) + "px";
    };
    // The box grows with the question (up to a point, then scrolls).
    const grow = () => {
      input.style.height = "auto";
      input.style.height = Math.min(input.scrollHeight + 2, Math.round(window.innerHeight * 0.4)) + "px";
      keepOnScreen();
    };
    input.addEventListener("input", () => { grow(); if (askState?.expanded) renderDock(); });

    // A mode chip (collapsed dock) unpacks with it right away; a row (Ctrl held) toggles it.
    // preventDefault keeps the cursor in the textarea.
    askState.dock?.addEventListener("mousedown", ev => {
      ev.preventDefault();
      const el = ev.target.closest?.("[data-mode]");
      if (!el) return;
      if (askState.expanded) { toggleAskMode(el.dataset.mode); renderDock(); }
      else submitAsk([el.dataset.mode]);
    });

    input.addEventListener("keydown", async ev => {
      if (ev.defaultPrevented) return; // a mode key, taken by the dock
      if (ev.key === "Escape") { ev.preventDefault(); closeAsk(true); return; }
      if (ev.key === "Enter" && !ev.shiftKey && !ev.isComposing) {
        ev.preventDefault();
        if (input.readOnly) return;
        if (!input.value.trim() && !docked) return; // one-step: the question is the point
        await submitAsk([]);
        return;
      }
      if ((ev.ctrlKey || ev.metaKey) && ev.code === "KeyC" && !input.value && input.selectionStart === input.selectionEnd) {
        // Nothing typed yet: Ctrl+C copies the highlighted phrase (as read, without KaTeX's hidden text) and closes.
        ev.preventDefault();
        const text = info.text;
        closeAsk(false);
        navigator.clipboard.writeText(text).then(() => toast("Copied"), () => toast("Couldn't copy", "bad"));
      }
    });

    renderDock();
    grow();
    // A letter still held from the highlight (one-step: a mode key) mustn't type into the box: wait until it's up.
    input.readOnly = true;
    input.focus();
    unlockAskWhenTypingKeysUp();
  }

  function unlockAskWhenTypingKeysUp() {
    if (!askBox) return;
    if ([...held].some(k => !MODIFIERS[k])) return;
    const input = askState.input;
    if (input.readOnly) { input.readOnly = false; input.value = ""; input.focus(); }
  }

  function closeAsk(announce) {
    if (!askBox) return;
    askBox.remove();
    askBox = null;
    askState = null;
    paintPreview(null);
    if (announce) toast("Highlight cancelled");
  }

  async function cancelRecent(copy) {
    const t = lastTrigger;
    lastTrigger = null;
    if (!t) return;
    // Make it disappear now; the server confirms a moment later.
    if (t.newAnchor) {
      vanishing.add(t.anchorId);
      document.querySelector(`.mm-card[data-anchor="${t.anchorId}"]`)?.classList.add("mm-vanish");
      paintAnchors();
      setTimeout(() => vanishing.delete(t.anchorId), 5000);
    } else {
      document.querySelector(`.mm-passage[data-passage="${t.passageId}"]`)?.classList.add("mm-vanish");
    }
    toast(copy ? "Copied — unpack cancelled" : "Unpack cancelled");
    if (copy) {
      try { await navigator.clipboard.writeText(t.text); } catch { }
    }
    await dotnet?.invokeMethodAsync("OnCancelRecent", t.passageId);
  }

  function forgetTrigger(passageId) {
    if (lastTrigger && lastTrigger.passageId === passageId) lastTrigger = null;
  }

  let hoverTimer = null;
  function hover(e) {
    const body = e.target.closest?.("[data-block]");
    if (!body) { document.body.classList.remove("mm-over-anchor"); hideGloss(); return; }
    const a = hitTest(e.clientX, e.clientY, anchorItems, body);
    document.body.classList.toggle("mm-over-anchor", !!a);
    const k = a ? null : hitTest(e.clientX, e.clientY, knownItems, body);
    clearTimeout(hoverTimer);
    if (k) hoverTimer = setTimeout(() => showGloss(k, e.clientX, e.clientY), 380);
    else hideGloss();
  }

  function showGloss(item, x, y) {
    if (!glossTip) {
      glossTip = document.createElement("div");
      glossTip.className = "mm-gloss-tip";
      document.body.appendChild(glossTip);
    }
    const t = item.term;
    glossTip.innerHTML = `<div class="k">you've unpacked this before</div><b></b><p></p>`;
    glossTip.querySelector("b").textContent = t.term;
    glossTip.querySelector("p").textContent = t.gist;
    glossTip.style.left = Math.min(x + 12, window.innerWidth - 340) + "px";
    glossTip.style.top = (y + 18) + "px";
    glossTip.classList.add("on");
  }

  function hideGloss() { glossTip?.classList.remove("on"); }

  // ------------------------------------------------------------- whimsy

  const calm = () => window.matchMedia?.("(prefers-reduced-motion: reduce)").matches;

  // Every doll on screen keeps an eye on the cursor.
  let lookQueued = false;
  function lookAtCursor() {
    if (lookQueued || calm()) return;
    lookQueued = true;
    requestAnimationFrame(() => {
      lookQueued = false;
      document.querySelectorAll("svg.doll").forEach(svg => {
        const r = svg.getBoundingClientRect();
        if (!r.width) return;
        const ex = r.left + r.width * .5, ey = r.top + r.height * (32 / 140); // eye line in the 100×140 doll
        const dx = lastMouse.x - ex, dy = lastMouse.y - ey;
        const d = Math.hypot(dx, dy) || 1;
        const k = Math.min(d / 160, 1) * 2.4 / d; // up to 2.4 doll units, easing in near the doll
        const eyes = svg.querySelector(".doll-eyes");
        if (eyes) eyes.style.translate = `${(dx * k).toFixed(2)}px ${(dy * k * .8).toFixed(2)}px`;
      });
    });
  }

  // Marking something understood throws a little handful of folk petals.
  function petalBurst(el) {
    if (calm()) return;
    const r = el.getBoundingClientRect();
    const cx = r.left + r.width / 2, cy = r.top + r.height / 2;
    const glyphs = ["✿", "❀", "✾", "❁", "✽"];
    const colors = ["var(--vermilion)", "var(--gold)", "var(--teal)", "var(--rose)", "var(--jade)"];
    for (let i = 0; i < 12; i++) {
      const p = document.createElement("span");
      p.className = "mm-petal";
      p.textContent = glyphs[i % glyphs.length];
      const a = (i / 12) * Math.PI * 2 + Math.random() * .5;
      const dist = 34 + Math.random() * 34;
      p.style.left = cx + "px";
      p.style.top = cy + "px";
      p.style.color = colors[i % colors.length];
      p.style.setProperty("--dx", (Math.cos(a) * dist).toFixed(1) + "px");
      p.style.setProperty("--dy", (Math.sin(a) * dist + 26).toFixed(1) + "px"); // drift down as they fall
      p.style.setProperty("--r", ((Math.random() - .5) * 540).toFixed(0) + "deg");
      p.style.animationDelay = (Math.random() * 60).toFixed(0) + "ms";
      document.body.appendChild(p);
      setTimeout(() => p.remove(), 1200);
    }
  }

  // ------------------------------------------------------ misc helpers

  function scrollToAnchor(id) {
    const el = document.querySelector(`.mm-card[data-anchor="${id}"]`);
    if (!el) return;
    el.scrollIntoView({ block: "center", behavior: "smooth" });
    el.classList.remove("flash");
    void el.offsetWidth;
    el.classList.add("flash");
    el.querySelector(".mm-card-head")?.focus({ preventScroll: true });
  }

  // "New question": the chat page may still be rendering, so try for a moment.
  function focusComposer() {
    let tries = 0;
    const tick = () => {
      const el = document.querySelector(".mm-composer textarea");
      if (el) el.focus();
      else if (tries++ < 25) setTimeout(tick, 40);
    };
    setTimeout(tick, 0);
  }

  function autoGrow(textarea, max) {
    if (!textarea || textarea.__mmGrow) return;
    textarea.__mmGrow = true;
    const grow = () => {
      textarea.style.height = "auto";
      textarea.style.height = Math.min(textarea.scrollHeight + 2, max || 320) + "px";
    };
    textarea.addEventListener("input", grow);
    grow();
  }

  function scrollToId(id, block) {
    const el = document.getElementById(id);
    if (!el) return;
    // Something inside the conversation going to the top (a new turn, whose answer streams in below it): glide.
    if ((block || "start") === "start" && el.parentElement?.closest(".mm-scroll")) glideToTop(el);
    else el.scrollIntoView({ block: block || "start", behavior: "smooth" });
  }

  function download(name, content, type) {
    const blob = new Blob([content], { type: type || "text/markdown;charset=utf-8" });
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = name;
    document.body.appendChild(a);
    a.click();
    setTimeout(() => { URL.revokeObjectURL(a.href); a.remove(); }, 500);
  }

  async function copy(text) {
    try { await navigator.clipboard.writeText(text); toast("Copied"); } catch { toast("Couldn't copy", "bad"); }
  }

  // Hotkey capture for the settings page: resolves with the chord held at its peak ("Control+Shift", "KeyQ"…).
  function captureHotkey() {
    return new Promise(resolve => {
      const down = new Set();
      let peak = [];
      const order = ["Control", "Alt", "Shift", "Meta"];
      const sortKeys = ks => [...ks].sort((a, b) => {
        const ia = order.indexOf(a), ib = order.indexOf(b);
        return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib) || a.localeCompare(b);
      });
      function kd(e) {
        e.preventDefault(); e.stopPropagation();
        if (e.key === "Escape" && down.size === 0) { cleanup(); resolve(null); return; }
        down.add(keyName(e));
        if (down.size >= peak.length) peak = sortKeys(down);
      }
      function ku(e) {
        e.preventDefault(); e.stopPropagation();
        down.delete(keyName(e));
        if (down.size === 0 && peak.length) { cleanup(); resolve(peak.join("+")); }
      }
      function cleanup() {
        window.removeEventListener("keydown", kd, true);
        window.removeEventListener("keyup", ku, true);
      }
      window.addEventListener("keydown", kd, true);
      window.addEventListener("keyup", ku, true);
    });
  }

  // ------------------------------------------------------- speech (quizzes)
  // The browser's own speech: synthesis for the tutor's voice, recognition for spoken answers. Recognition in
  // Chrome/Edge is a cloud service (Google/Microsoft); local voices synthesise on this computer.

  let recog = null, utterance = null;

  function speechSupport() {
    return { tts: "speechSynthesis" in window, stt: !!(window.SpeechRecognition || window.webkitSpeechRecognition) };
  }

  function voices() {
    return ("speechSynthesis" in window ? speechSynthesis.getVoices() : [])
      .map(v => ({ name: v.name, lang: v.lang, local: v.localService }))
      .sort((a, b) => (b.local - a.local) || a.name.localeCompare(b.name));
  }

  function pickVoice(name) {
    const all = speechSynthesis.getVoices();
    if (name) { const v = all.find(x => x.name === name); if (v) return v; }
    const lang = (navigator.language || "en-US").slice(0, 2).toLowerCase();
    const mine = all.filter(v => (v.lang || "").toLowerCase().startsWith(lang) && v.localService);
    return mine.find(v => /natural|neural/i.test(v.name)) ?? mine.find(v => v.default) ?? mine[0] ?? null;
  }

  // Reads text aloud; tells ref.OnSpoken() when it finishes (not when it's cut off by stopSpeaking).
  function speak(text, voiceName, ref) {
    if (!("speechSynthesis" in window)) { ref?.invokeMethodAsync("OnSpoken"); return; }
    stopSpeaking();
    const u = new SpeechSynthesisUtterance(text);
    const v = pickVoice(voiceName);
    if (v) { u.voice = v; u.lang = v.lang; }
    u.rate = 1.05;
    const done = () => {
      if (u.mmDone) return;
      u.mmDone = true;
      if (utterance === u) utterance = null;
      if (!u.mmCancelled) ref?.invokeMethodAsync("OnSpoken");
    };
    u.onend = done;
    u.onerror = done;
    utterance = u;
    speechSynthesis.speak(u);
  }

  function stopSpeaking() {
    if (utterance) utterance.mmCancelled = true;
    utterance = null;
    try { speechSynthesis.cancel(); } catch { }
  }

  // Dictation: streams the transcript so far to ref.OnSpeech(text), and finishes with ref.OnSpeechEnd(text) after
  // a pause (2.5 s without new words), on stopListening(), or when the browser gives up.
  function listen(ref) {
    const R = window.SpeechRecognition || window.webkitSpeechRecognition;
    if (!R) return false;
    stopSpeaking();
    stopListening();
    const r = new R();
    r.lang = navigator.language || "en-US";
    r.continuous = true;
    r.interimResults = true;
    let finalText = "", heard = "", pause = null;
    r.onresult = e => {
      let fin = "", interim = "";
      for (let i = 0; i < e.results.length; i++) {
        if (e.results[i].isFinal) fin += e.results[i][0].transcript;
        else interim += e.results[i][0].transcript;
      }
      finalText = fin;
      heard = (fin + " " + interim).replace(/\s+/g, " ").trim();
      ref.invokeMethodAsync("OnSpeech", heard);
      clearTimeout(pause);
      pause = setTimeout(() => { try { r.stop(); } catch { } }, 2500);
    };
    r.onerror = e => { if (e.error !== "aborted") ref.invokeMethodAsync("OnSpeechError", e.error || "error"); };
    r.onend = () => {
      clearTimeout(pause);
      if (recog === r) recog = null;
      ref.invokeMethodAsync("OnSpeechEnd", (heard || finalText).trim());
    };
    recog = r;
    try { r.start(); } catch { recog = null; return false; }
    return true;
  }

  function stopListening() {
    const r = recog;
    recog = null;
    try { r?.stop(); } catch { }
  }

  // Enter submits the textarea's form; Shift+Enter keeps a new line.
  function submitOnEnter(textarea) {
    if (!textarea || textarea.mmEnter) return;
    textarea.mmEnter = true;
    textarea.addEventListener("keydown", e => {
      if (e.key === "Enter" && !e.shiftKey && !e.isComposing) {
        e.preventDefault();
        textarea.form?.requestSubmit();
      }
    });
  }

  // ------------------------------------------------------------ composer

  function initComposer(textarea, ref) {
    if (!textarea || textarea.__mm) return;
    textarea.__mm = true;
    const autosize = () => {
      textarea.style.height = "auto";
      textarea.style.height = Math.min(textarea.scrollHeight, 260) + "px";
    };
    textarea.addEventListener("input", () => {
      autosize();
      const upto = textarea.value.slice(0, textarea.selectionStart);
      const m = upto.match(/(?:^|\s)@([^\s@]{0,40})$/);
      ref.invokeMethodAsync("OnMentionQuery", m ? m[1] : null);
    });
    textarea.addEventListener("keydown", e => {
      if (mentionOpen) {
        if (e.key === "ArrowDown" || e.key === "ArrowUp") { e.preventDefault(); ref.invokeMethodAsync("MoveMention", e.key === "ArrowDown" ? 1 : -1); return; }
        if (e.key === "Enter" || e.key === "Tab") { e.preventDefault(); ref.invokeMethodAsync("PickMention"); return; }
        if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); ref.invokeMethodAsync("OnMentionQuery", null); return; }
      }
      if (e.key === "Enter" && !e.shiftKey && !e.isComposing) {
        e.preventDefault();
        ref.invokeMethodAsync("Submit", textarea.value);
      }
    });
    autosize();
  }

  function setMentionOpen(open) { mentionOpen = !!open; }

  function stripMentionToken(textarea) {
    const pos = textarea.selectionStart;
    const upto = textarea.value.slice(0, pos);
    const m = upto.match(/(?:^|\s)@([^\s@]{0,40})$/);
    if (!m) return textarea.value;
    const start = pos - m[0].length + (m[0].startsWith("@") ? 0 : 1);
    textarea.value = textarea.value.slice(0, start) + textarea.value.slice(pos);
    textarea.selectionStart = textarea.selectionEnd = start;
    textarea.dispatchEvent(new Event("input"));
    return textarea.value;
  }

  function getValue(textarea) { return textarea?.value ?? ""; }

  function setValue(textarea, value) {
    textarea.value = value;
    textarea.dispatchEvent(new Event("input"));
    textarea.focus();
  }

  return {
    init, configure, refresh, setGlossary, toast, scrollToAnchor, scrollToId, download, copy, captureHotkey,
    prettyBinding, initComposer, setMentionOpen, stripMentionToken, setValue, getValue, forgetTrigger,
    speechSupport, voices, speak, stopSpeaking, listen, stopListening, submitOnEnter, focusComposer, autoGrow,
  };
})();
