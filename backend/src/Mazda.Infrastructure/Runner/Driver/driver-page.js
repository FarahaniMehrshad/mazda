// MAZDA "learn automatically": page-side snapshot for the browser driver.
//
// Evaluated by the driver spec (page.evaluateHandle) whenever the agent needs
// to see the page. It is a single function expression called with
//
//   { max: number,        cap on listed controls
//     prev: Element[],    the elements of the previous snapshot,
//     prevRefs: number[], and their ref numbers (same order)
//     next: number }      the number the next new control gets
//
// and returns { data, els, refs, dlg }:
//   data  JSON: url, title, dialog, popup, regions, elements, headings, alerts,
//         total, covered, next, aria (the visible text of the popup and the
//         dialog, main, or body)
//   els   the listed elements, same order as data.elements (the driver keeps
//         them as handles, keyed by ref number, so nothing is ever written
//         into the page; the recorder watching the same tab sees no change
//         from the driver)
//   dlg   the open modal dialog element, or null
//
// Refs are stable: a control still on the page keeps the ref it had in the
// previous snapshot, and a new one gets the next unused number. So the agent
// can be shown only what changed after an action.
//
// The role / name / sensitivity rules are a small copy of the recorder's
// (recorder-page.js), so the agent and the recording describe controls alike.
(function mzDriverObserve(opts) {
  'use strict';
  var MAX = (opts && opts.max) || 300;
  var PREV = (opts && opts.prev) || [];
  var PREV_REFS = (opts && opts.prevRefs) || [];
  var nextRef = (opts && opts.next) || 1;
  // Elements looked at for a pointer cursor; open popups are looked at first.
  var SCAN = (opts && opts.scan) || 20000;

  function clean(s, max) {
    if (s == null) return '';
    s = String(s).replace(/\s+/g, ' ').trim();
    max = max || 100;
    return s.length > max ? s.slice(0, max) + '…' : s;
  }

  function isElement(n) { return !!n && n.nodeType === 1; }

  // ── Sensitivity (same rules as the recorder) ─────────────────────
  var SENSITIVE_RE = /pass|secret|token|otp|cvv|cvc|card|iban|ssn|pin\b/i;
  var SENSITIVE_AC = /cc-|one-time-code|current-password|new-password/i;
  function isSensitive(el) {
    if (!isElement(el)) return false;
    try { if (el.closest && el.closest('[data-mz-mask],[data-private],[data-sensitive]')) return true; } catch (_) { }
    var type = (el.getAttribute('type') || '').toLowerCase();
    if (type === 'password') return true;
    if (SENSITIVE_AC.test(el.getAttribute('autocomplete') || '')) return true;
    var hay = [el.getAttribute('name'), el.id, el.getAttribute('aria-label'), el.getAttribute('placeholder')]
      .filter(Boolean).join(' ');
    return SENSITIVE_RE.test(hay);
  }

  // ── Shadow roots: found once, searched by every query ────────────
  var shadows = [];
  (function collect(root) {
    var all;
    try { all = root.querySelectorAll('*'); } catch (_) { return; }
    for (var i = 0; i < all.length; i++) {
      if (all[i].shadowRoot) { shadows.push(all[i].shadowRoot); collect(all[i].shadowRoot); }
    }
  })(document);

  function queryAll(scope, sel, out) {
    out = out || [];
    try { scope.querySelectorAll(sel).forEach(function (e) { out.push(e); }); } catch (_) { }
    for (var i = 0; i < shadows.length; i++) {
      var host = shadows[i].host;
      if (scope !== document && !(scope.contains && scope.contains(host))) continue;
      try { shadows[i].querySelectorAll(sel).forEach(function (e) { out.push(e); }); } catch (_) { }
    }
    return out;
  }

  // ── Roles / names ────────────────────────────────────────────────
  function implicitRole(el) {
    var t = el.tagName.toLowerCase();
    switch (t) {
      case 'button': return 'button';
      case 'a': return el.hasAttribute('href') ? 'link' : null;
      case 'select': return (el.multiple || el.size > 1) ? 'listbox' : 'combobox';
      case 'textarea': return 'textbox';
      case 'option': return 'option';
      case 'summary': return 'button';
      case 'dialog': return 'dialog';
      case 'nav': return 'navigation';
      case 'main': return 'main';
      case 'header': return 'banner';
      case 'footer': return 'contentinfo';
      case 'aside': return 'complementary';
      case 'form': return 'form';
      case 'table': return 'table';
      case 'h1': case 'h2': case 'h3': case 'h4': case 'h5': case 'h6': return 'heading';
      case 'input': {
        var ty = (el.getAttribute('type') || 'text').toLowerCase();
        if (ty === 'button' || ty === 'submit' || ty === 'reset' || ty === 'image') return 'button';
        if (ty === 'checkbox') return 'checkbox';
        if (ty === 'radio') return 'radio';
        if (ty === 'range') return 'slider';
        if (ty === 'number') return 'spinbutton';
        if (ty === 'search') return 'searchbox';
        if (ty === 'file') return 'button';
        return el.hasAttribute('list') ? 'combobox' : 'textbox';
      }
    }
    if (el.isContentEditable) return 'textbox';
    return null;
  }

  function roleOf(el) {
    var r = (el.getAttribute('role') || '').trim().split(/\s+/)[0];
    return r || implicitRole(el) || '';
  }

  function byIds(ids) {
    return ids.split(/\s+/).map(function (id) { var n = document.getElementById(id); return n ? n.textContent : ''; }).join(' ');
  }

  function humanize(s) {
    return String(s || '').replace(/^#/, '').replace(/([a-z])([A-Z])/g, '$1 $2').replace(/[-_.:]+/g, ' ').toLowerCase().trim();
  }

  function attrOf(el, names) {
    for (var i = 0; i < names.length; i++) {
      var v = el.getAttribute && el.getAttribute(names[i]);
      if (v && clean(v)) return clean(v);
    }
    return '';
  }

  // Where icon-only controls keep their meaning: a tooltip, a title, the
  // icon's own name. Looked for on the control and a few of its descendants.
  var TIP_ATTRS = ['title', 'data-tooltip', 'data-title', 'data-original-title', 'data-tip', 'tooltip',
    'mattooltip', 'ng-reflect-message', 'ng-reflect-tooltip', 'aria-label'];
  var ICON_ATTRS = ['svgicon', 'fonticon', 'data-mat-icon-name', 'icon', 'name', 'type',
    'ng-reflect-svg-icon', 'ng-reflect-font-icon', 'ng-reflect-icon', 'ng-reflect-name', 'ng-reflect-type'];
  function iconName(el) {
    var d = el.getAttribute('aria-describedby');
    if (d && clean(byIds(d))) return clean(byIds(d));
    var nodes = [el];
    try { nodes = nodes.concat(Array.prototype.slice.call(el.querySelectorAll('*'), 0, 40)); } catch (_) { }
    for (var i = 0; i < nodes.length; i++) {
      var n = nodes[i];
      var tag = n.tagName.toLowerCase();
      var v = attrOf(n, TIP_ATTRS);
      if (!v && tag === 'img') v = clean(n.getAttribute('alt') || '');
      if (!v && tag === 'title' && n.closest('svg')) v = clean(n.textContent);
      if (!v && tag === 'use') {
        var href = n.getAttribute('href') || n.getAttribute('xlink:href') || '';
        if (href.indexOf('#') >= 0) v = clean(humanize(href.slice(href.indexOf('#') + 1)));
      }
      // A custom element (an icon component): the attributes that usually name the icon.
      if (!v && tag.indexOf('-') > 0) v = humanize(attrOf(n, ICON_ATTRS));
      if (v) return clean(v);
    }
    return '';
  }

  function accName(el) {
    var al = el.getAttribute('aria-label');
    if (al && clean(al)) return clean(al);
    var lb = el.getAttribute('aria-labelledby');
    if (lb && clean(byIds(lb))) return clean(byIds(lb));
    var tag = el.tagName.toLowerCase();
    if (tag === 'input' || tag === 'textarea' || tag === 'select') {
      if (el.labels && el.labels.length) return clean(el.labels[0].textContent);
      var ty = (el.getAttribute('type') || '').toLowerCase();
      if ((ty === 'submit' || ty === 'button' || ty === 'reset') && el.value) return clean(el.value);
      return clean(el.getAttribute('placeholder') || el.getAttribute('title') || el.getAttribute('name') || '');
    }
    if (tag === 'img') return clean(el.getAttribute('alt') || '');
    var title = el.getAttribute('title');
    if (isSensitive(el)) return title ? clean(title) : '';
    var content = clean(el.innerText || el.textContent || '');
    if (content) return content;
    return iconName(el);
  }

  // A drop area's name: its label, a heading or title inside, or the text just before it.
  function zoneName(el) {
    var n = el.getAttribute('aria-label') || (el.getAttribute('aria-labelledby') ? byIds(el.getAttribute('aria-labelledby')) : '');
    if (clean(n)) return clean(n, 80);
    // A label of the area itself, not the title of an item dropped in it.
    var hs = el.querySelectorAll('h1,h2,h3,h4,h5,h6,legend,label,[class*=title],[class*=header],[class*=placeholder]');
    for (var i = 0; i < hs.length; i++) {
      if (hs[i].closest(DRAG_SEL)) continue;
      if (clean(hs[i].textContent)) return clean(hs[i].textContent, 80);
    }
    var prev = el.previousElementSibling;
    if (prev && clean(prev.textContent) && clean(prev.textContent).length <= 60) return clean(prev.textContent, 60);
    return clean(el.innerText, 60);
  }

  // For a control with no name: what its classes say ("chart icon").
  var GENERIC_CLASS = /^(ng-|cdk-|mat-|mdc-|d-|p[xytblrse]?-|m[xytblrse]?-|col|row$|flex|align-|justify-|w-|h-|icon-\d|text-|bg-|border|rounded|shadow|position-|gap-|active$|selected$|disabled$|hover|focus|is-|has-|show$|fade|ripple|custom-scroll|clearfix|float-)/i;
  function hintOf(el) {
    var words = [];
    if (el.tagName.indexOf('-') > 0) words.push(el.tagName.toLowerCase());
    [el, el.firstElementChild].forEach(function (n) {
      if (!n || !n.classList) return;
      n.classList.forEach(function (c) { if (c.length > 2 && !GENERIC_CLASS.test(c) && words.indexOf(c) < 0) words.push(c); });
    });
    return clean(words.slice(0, 3).map(humanize).join(', '), 60);
  }

  // Its place among same-tag siblings ("3/8"), to tell unnamed tiles apart.
  function posOf(el) {
    var p = el.parentElement;
    if (!p) return '';
    var same = Array.prototype.filter.call(p.children, function (c) { return c.tagName === el.tagName; });
    return same.length < 2 ? '' : (same.indexOf(el) + 1) + '/' + same.length;
  }

  // ── Visibility ───────────────────────────────────────────────────
  function visible(el) {
    var r = el.getBoundingClientRect();
    if (r.width < 2 || r.height < 2) return false;
    var cs = getComputedStyle(el);
    if (cs.visibility === 'hidden' || cs.display === 'none' || Number(cs.opacity) === 0) return false;
    return true;
  }
  function inView(el) {
    var r = el.getBoundingClientRect();
    return r.bottom > 0 && r.right > 0 && r.top < innerHeight && r.left < innerWidth;
  }

  var INTERACTIVE = [
    'a[href]', 'button', 'input:not([type=hidden])', 'select', 'textarea', 'summary',
    '[contenteditable=""]', '[contenteditable="true"]',
    '[role=button]', '[role=link]', '[role=checkbox]', '[role=radio]', '[role=switch]', '[role=tab]',
    '[role=menuitem]', '[role=menuitemcheckbox]', '[role=menuitemradio]', '[role=option]', '[role=combobox]',
    '[role=textbox]', '[role=searchbox]', '[role=slider]', '[role=spinbutton]', '[role=treeitem]',
    '[tabindex]:not([tabindex="-1"])', '[onclick]',
  ].join(',');
  // Kept apart from INTERACTIVE: a button inside a draggable item is still its own control.
  var DRAG_SEL = '[draggable=true],.cdk-drag';
  var DROP_SEL = '.cdk-drop-list,[dropzone]';
  function isDraggable(el) {
    return el.getAttribute('draggable') === 'true' || !!(el.classList && el.classList.contains('cdk-drag'));
  }
  function isDropZone(el) { try { return el.matches(DROP_SEL); } catch (_) { return false; } }

  // ── The open modal, if any: while it is open only its controls count ──
  var DIALOG_SEL = 'dialog[open],[role=dialog],[role=alertdialog],[aria-modal=true]';
  var dialogs = queryAll(document, DIALOG_SEL).filter(visible);
  var dlg = dialogs.length ? dialogs[dialogs.length - 1] : null;

  function dialogName(d) {
    var n = d.getAttribute('aria-label') || (d.getAttribute('aria-labelledby') ? byIds(d.getAttribute('aria-labelledby')) : '');
    if (clean(n)) return clean(n, 80);
    var h = d.querySelector('h1,h2,h3,h4,[role=heading],legend,.section-title');
    return h ? clean(h.textContent, 80) : '';
  }

  // ── Open popups (menus, dropdown panels, overlays): listed first ──
  function isOpenPopup(el) {
    if (!visible(el)) return false;
    if (el.classList && el.classList.contains('cdk-overlay-pane')) return true;
    try { if (el.hasAttribute('popover') && el.matches(':popover-open')) return true; } catch (_) { }
    var r = el.getAttribute('role');
    if (r === 'menu' || r === 'listbox') {
      var p = getComputedStyle(el).position;
      return p === 'fixed' || p === 'absolute' || !!el.closest('.cdk-overlay-container');
    }
    return false;
  }
  var popups = queryAll(document, '.cdk-overlay-pane,[popover],[role=menu],[role=listbox]')
    .filter(isOpenPopup)
    .filter(function (p) { return !(dlg && p.contains(dlg)); });   // the dialog's own pane is the dialog
  popups = popups.filter(function (p) { return !popups.some(function (q) { return q !== p && q.contains(p); }); });

  function inPopup(el) {
    for (var i = 0; i < popups.length; i++) if (popups[i].contains(el)) return popups[i];
    return null;
  }
  function inScope(el) { return !!inPopup(el) || !dlg || dlg.contains(el); }

  // ── Regions ──────────────────────────────────────────────────────
  var LANDMARK = [
    'dialog', '[role=dialog]', '[role=alertdialog]', 'nav', '[role=navigation]', 'header', '[role=banner]',
    'footer', '[role=contentinfo]', 'aside', '[role=complementary]', 'main', '[role=main]', 'form', '[role=form]',
    '[role=search]', 'section', '[role=region]', '[role=tablist]', '[role=menu]', '[role=menubar]', '[role=listbox]',
    '[role=grid]', 'table', '[role=toolbar]', 'fieldset',
  ].join(',');
  var regionKeys = new Map();
  var regions = [];
  function regionOf(el) {
    var r = null;
    try { r = el.parentElement && el.parentElement.closest(LANDMARK); } catch (_) { }
    if (!r) return '';
    if (regionKeys.has(r)) return regionKeys.get(r);
    var key = 'r' + (regions.length + 1);
    regionKeys.set(r, key);
    var kind = roleOf(r) || r.tagName.toLowerCase();
    if (kind === 'banner') kind = 'header';
    if (kind === 'contentinfo') kind = 'footer';
    var name = r.getAttribute('aria-label') || (r.getAttribute('aria-labelledby') ? byIds(r.getAttribute('aria-labelledby')) : '');
    if (!clean(name)) {
      var h = r.querySelector('h1,h2,h3,h4,h5,h6,[role=heading],legend,caption,.section-title');
      name = h ? h.textContent : '';
    }
    regions.push({ key: key, kind: kind, name: clean(name, 80) });
    return key;
  }

  // ── Controls ─────────────────────────────────────────────────────
  var roots = popups.concat([dlg || document]);
  var found = [];
  var pointerFound = new Set();
  roots.forEach(function (r) {
    queryAll(r, INTERACTIVE, found);
    queryAll(r, DRAG_SEL, found);
    queryAll(r, DROP_SEL, found);
  });

  // Clickable things without a role (a div or a custom element with a click
  // handler and a pointer cursor), of any tag. cursor is inherited, so only
  // the outermost pointer element counts, not the icon inside it.
  var cursorCache = new Map();
  function cursorOf(n) {
    if (cursorCache.has(n)) return cursorCache.get(n);
    var c = '';
    try { c = getComputedStyle(n).cursor; } catch (_) { }
    cursorCache.set(n, c);
    return c;
  }
  var POINTER = { pointer: 1, grab: 1, move: 1 };
  var SKIP_TAG = { HTML: 1, HEAD: 1, BODY: 1, SCRIPT: 1, STYLE: 1, LINK: 1, META: 1, NOSCRIPT: 1, TEMPLATE: 1, BR: 1 };

  // A pointer container whose children are a row of same-looking tiles (and
  // which has no text of its own) is a set of choices: its tiles are listed.
  function tilesOf(c) {
    var kids = Array.prototype.filter.call(c.children, visible);
    if (kids.length < 2) return null;
    var key = kids[0].tagName + '|' + (kids[0].getAttribute('class') || '');
    for (var i = 1; i < kids.length; i++) if (kids[i].tagName + '|' + (kids[i].getAttribute('class') || '') !== key) return null;
    for (var j = 0; j < c.childNodes.length; j++) {
      var n = c.childNodes[j];
      if (n.nodeType === 3 && n.textContent.trim()) return null;
    }
    var cr = c.getBoundingClientRect(), area = cr.width * cr.height;
    if (!area) return null;
    for (var k = 0; k < kids.length; k++) {
      var kr = kids[k].getBoundingClientRect();
      if (kr.width * kr.height > area * 0.6) return null;
    }
    return kids;
  }

  var scanned = 0;
  for (var ri = 0; ri < roots.length && scanned < SCAN; ri++) {
    var all = queryAll(roots[ri], '*');
    for (var i = 0; i < all.length && scanned < SCAN; i++) {
      var c = all[i];
      if (pointerFound.has(c)) continue;
      scanned++;
      if (SKIP_TAG[c.tagName] || c.ownerSVGElement) continue;   // never the inside of an svg
      try {
        if (!POINTER[cursorOf(c)]) continue;
        if (c.parentElement && POINTER[cursorOf(c.parentElement)]) continue;
        if (c.closest(INTERACTIVE)) continue;
        if (c.querySelector(INTERACTIVE)) continue;
        var tiles = tilesOf(c);
        (tiles || [c]).forEach(function (t) { found.push(t); pointerFound.add(t); });
        pointerFound.add(c);
      } catch (_) { }
    }
  }

  // Under something on top of it (a menu's backdrop, an overlay, a fixed bar):
  // a click would land on that instead, so the control is not listed.
  function onTopLayer(n) {
    for (var k = 0; n && k < 20; k++, n = n.parentElement) {
      if (inPopup(n) || (dlg && dlg.contains(n))) return true;
      var cls = typeof n.className === 'string' ? n.className : '';
      if (/backdrop|overlay/i.test(cls)) return true;
      try { if (getComputedStyle(n).position === 'fixed') return true; } catch (_) { }
    }
    return false;
  }
  function covered(el) {
    var r = el.getBoundingClientRect();
    if (!(r.bottom > 0 && r.right > 0 && r.top < innerHeight && r.left < innerWidth)) return false;   // off screen: cannot tell
    var root = el.getRootNode && el.getRootNode();
    var from = root && root.elementFromPoint ? root : document;
    var y = Math.min(Math.max(r.top + r.height / 2, 1), innerHeight - 1);
    var xs = [r.left + r.width / 2, r.left + r.width * 0.25, r.left + r.width * 0.75];
    var hitOther = null;
    for (var i = 0; i < xs.length; i++) {
      var x = Math.min(Math.max(xs[i], 1), innerWidth - 1);
      var hit = from.elementFromPoint(x, y);
      if (!hit || hit === el || el.contains(hit) || hit.contains(el)) return false;
      hitOther = hit;
    }
    return !!hitOther && onTopLayer(hitOther);
  }

  var seen = new Set();
  var picked = [];
  var coveredCount = 0;
  for (var j = 0; j < found.length; j++) {
    var el = found[j];
    if (seen.has(el)) continue;
    seen.add(el);
    if (!visible(el)) continue;
    if (!inScope(el)) continue;
    // A control inside another listed control (an icon in a button) is the same control.
    var parentCtl = el.parentElement && el.parentElement.closest(INTERACTIVE);
    if (parentCtl && seen.has(parentCtl) && roleOf(el) !== 'checkbox' && el.tagName !== 'INPUT' && !isDraggable(el)) continue;
    if (covered(el)) { coveredCount++; continue; }
    picked.push(el);
  }

  // Popup controls first: they are what the user is looking at.
  if (popups.length) {
    picked = picked.filter(inPopup).concat(picked.filter(function (e) { return !inPopup(e); }));
  }

  var total = picked.length;
  if (picked.length > MAX) {
    // Keep what is on screen first, then the rest in page order.
    var on = picked.filter(inView), off = picked.filter(function (e) { return !inView(e); });
    var keep = new Set(on.concat(off).slice(0, MAX));
    picked = picked.filter(function (e) { return keep.has(e); });
  }

  var elements = [];
  var refNums = [];
  var popupWithControls = null;
  for (var k = 0; k < picked.length; k++) {
    var e = picked[k];
    var tag = e.tagName.toLowerCase();
    var drop = isDropZone(e);
    var drag = isDraggable(e);
    var role = roleOf(e) || (drop ? 'dropzone' : drag && cursorOf(e) !== 'pointer' ? 'item' : 'clickable');
    var sensitive = isSensitive(e);
    var name = drop && !roleOf(e) ? zoneName(e) : accName(e);
    var was = PREV.indexOf(e);
    var num = was >= 0 && PREV_REFS[was] ? PREV_REFS[was] : nextRef++;
    refNums.push(num);
    var item = {
      ref: 'e' + num,
      role: role,
      name: name,
      tag: tag,
      region: regionOf(e),
      inView: inView(e),
      sensitive: sensitive,
      disabled: !!e.disabled || e.getAttribute('aria-disabled') === 'true',
    };
    if (!name) {
      var hint = hintOf(e);
      if (hint) item.hint = hint;
      var pos = posOf(e);
      if (pos) item.pos = pos;
    }
    if (drag) item.draggable = true;
    if (tag === 'input') item.type = (e.getAttribute('type') || 'text').toLowerCase();
    if (tag === 'input' || tag === 'textarea' || tag === 'select') {
      var t = item.type || '';
      if (t === 'checkbox' || t === 'radio') item.checked = !!e.checked;
      else if (!sensitive) item.value = clean(tag === 'select' && e.selectedOptions && e.selectedOptions[0] ? e.selectedOptions[0].textContent : e.value, 120);
    } else if (e.isContentEditable && !sensitive) {
      item.value = clean(e.innerText, 120);
    }
    var ac = e.getAttribute('aria-checked');
    if (ac === 'true' || ac === 'false') item.checked = ac === 'true';
    var ax = e.getAttribute('aria-expanded');
    if (ax === 'true' || ax === 'false') item.expanded = ax === 'true';
    var sel = e.getAttribute('aria-selected');
    if (sel === 'true' && item.checked === undefined) item.checked = true;
    if (tag === 'select' && e.options) {
      item.options = Array.prototype.slice.call(e.options, 0, 30).map(function (o) { return clean(o.textContent, 60); });
    }
    if (!popupWithControls) popupWithControls = inPopup(e);
    elements.push(item);
  }

  function popupName(p) {
    var inner = p.querySelector('[role=menu],[role=listbox]') || p;
    return dialogName(inner) || dialogName(p) || roleOf(inner) || 'popup';
  }

  // ── Context: headings and messages ───────────────────────────────
  var headings = queryAll(dlg || document, 'h1,h2,h3,[role=heading]').filter(visible)
    .map(function (h) { return clean(h.textContent, 100); }).filter(Boolean).slice(0, 20);
  var alerts = queryAll(document, '[role=alert],[role=status],[aria-live=assertive],[aria-live=polite]')
    .filter(visible).map(function (a) { return clean(a.innerText || a.textContent, 200); }).filter(Boolean).slice(0, 5);

  // What the page says, for checking a result: visible text only. innerText
  // never includes form values, so typed input does not leave the page here.
  function textOf(n) { return String((n && n.innerText) || '').replace(/[ \t ]+/g, ' ').replace(/\s*\n\s*/g, '\n').trim(); }
  var text = '';
  try {
    var parts = popups.map(textOf).filter(Boolean);
    parts.push(textOf(dlg || document.querySelector('main,[role=main]') || document.body));
    text = parts.join('\n');
    if (text.length > 8000) text = text.slice(0, 8000) + '…';
  } catch (_) { }

  return {
    data: {
      url: location.href,
      title: document.title,
      dialog: dlg ? (dialogName(dlg) || 'dialog') : null,
      popup: popupWithControls ? popupName(popupWithControls) : null,
      regions: regions,
      elements: elements,
      headings: headings,
      alerts: alerts,
      total: total,
      covered: coveredCount,
      next: nextRef,
      aria: text,
    },
    els: picked,
    refs: refNums,
    dlg: dlg,
  };
})
