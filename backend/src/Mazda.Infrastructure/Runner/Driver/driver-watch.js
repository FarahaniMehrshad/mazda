// MAZDA "learn automatically": did an action redraw a chart?
//
// A canvas redraw changes no element, so the agent's text view says "nothing
// visible" after a drag that rebuilt a chart. This watch finds such drawn
// changes so the driver can attach a picture of just that chart.
//
// Two self-contained functions (Playwright sends each one's source):
//
//   arm()            before the action. Returns the watch (kept as a handle):
//                    a MutationObserver plus a fingerprint of every canvas.
//   collect(w, opt)  after the action settled. opt = { target, hover }.
//                    Returns null, or { areas, shot, why }.
//
// Nothing is written into the page: a MutationObserver changes nothing, and
// canvases are fingerprinted by copying them into Mazda's own OffscreenCanvas.
// getContext is never called on the app's canvases (on one without a context
// yet it would create one, and an app that later wants WebGL would break).
({
  arm: function mzWatchArm() {
    'use strict';
    var SIDE = 96;
    function print(c) {
      try {
        if (c.width < 1 || c.height < 1) return null;
        var o = new OffscreenCanvas(SIDE, SIDE);
        var x = o.getContext('2d', { willReadFrequently: true });
        x.drawImage(c, 0, 0, SIDE, SIDE);
        var d = x.getImageData(0, 0, SIDE, SIDE).data;
        var h = 2166136261 >>> 0;
        for (var i = 0; i < d.length; i++) h = Math.imul(h ^ d[i], 16777619) >>> 0;
        return c.width + 'x' + c.height + ':' + h;
      } catch (e) { return null; }   // tainted (cross-origin) or not drawable
    }
    var w = { print: print, prints: new Map(), touched: new Map(), added: [], obs: null };
    var all = document.querySelectorAll('canvas');
    for (var i = 0; i < all.length; i++) {
      var r = all[i].getBoundingClientRect();
      if (r.width < 40 || r.height < 40) continue;
      var p = print(all[i]);
      if (p) w.prints.set(all[i], p);
    }
    // Changes inside an <svg>: counted per outermost svg.
    function outerSvg(n) {
      var e = n && (n.nodeType === 1 ? n : n.parentElement);
      var top = null;
      while (e && e !== document.documentElement) {
        if (e.namespaceURI === 'http://www.w3.org/2000/svg' && e.tagName.toLowerCase() === 'svg') top = e;
        e = e.parentElement;
      }
      return top;
    }
    w.obs = new MutationObserver(function (ms) {
      for (var i = 0; i < ms.length; i++) {
        var m = ms[i];
        if (m.type === 'childList') {
          for (var j = 0; j < m.addedNodes.length; j++) {
            var a = m.addedNodes[j];
            if (a.nodeType !== 1) continue;
            if (a.tagName === 'CANVAS') w.added.push(a);
            else if (a.querySelectorAll) { var cs = a.querySelectorAll('canvas'); for (var k = 0; k < cs.length; k++) w.added.push(cs[k]); }
            var s = a.tagName.toLowerCase() === 'svg' && !outerSvg(a.parentNode) ? a : outerSvg(a);
            if (s) w.touched.set(s, (w.touched.get(s) || 0) + 1 + (a.querySelectorAll ? a.querySelectorAll('*').length : 0));
          }
          var t = outerSvg(m.target);
          if (t && m.removedNodes.length) w.touched.set(t, (w.touched.get(t) || 0) + m.removedNodes.length);
        } else {
          var o = outerSvg(m.target);
          if (o) w.touched.set(o, (w.touched.get(o) || 0) + 1);
        }
      }
    });
    w.obs.observe(document.documentElement, { subtree: true, childList: true, attributes: true, characterData: true });
    return w;
  },

  collect: async function mzWatchCollect(w, opt) {
    'use strict';
    w.obs.disconnect();
    var MIN = 40, SVG_MIN = 80, SVG_NODES = 20, PAD = 8, MAX_AREAS = 2, MAX_SHARE = 0.4;
    var vw = innerWidth, vh = innerHeight;
    var drawn = [];
    // Canvases: changed, or added during the action.
    var changed = [];
    w.prints.forEach(function (p, c) { if (c.isConnected && w.print(c) !== p) changed.push(c); });
    for (var i = 0; i < w.added.length; i++) {
      var c = w.added[i];
      if (c.isConnected && !w.prints.has(c) && changed.indexOf(c) < 0) {
        var r0 = c.getBoundingClientRect();
        if (r0.width >= MIN && r0.height >= MIN) changed.push(c);
      }
    }
    // Wait out an animation: until a reading matches the one before (at most 1.5 s).
    if (changed.length) {
      var last = changed.map(w.print), end = Date.now() + 1500;
      while (Date.now() < end) {
        await new Promise(function (r) { setTimeout(r, 100); });
        var now = changed.map(w.print);
        var same = now.every(function (v, k) { return v === last[k]; });
        last = now;
        if (same) break;
      }
    }
    for (var j = 0; j < changed.length; j++) drawn.push(changed[j]);
    // Large SVG charts with many changed nodes (icons and spinners are smaller or change less).
    w.touched.forEach(function (n, s) {
      if (!s.isConnected || n < SVG_NODES) return;
      var r = s.getBoundingClientRect();
      if (r.width >= SVG_MIN && r.height >= SVG_MIN) drawn.push(s);
    });
    if (!drawn.length) return null;

    // Widen each to its card: the largest of up to 8 sized ancestors at most
    // 2.5x its area. Wrappers without a box of their own (a custom element
    // like <morva-bar-chart>, display: contents) are passed through, not counted.
    function sized(b) { return b.width >= 1 && b.height >= 1; }
    function cardOf(e) {
      var r = e.getBoundingClientRect(), area = r.width * r.height, best = e, x = e.parentElement;
      for (var k = 0; k < 8 && x && x !== document.body; x = x.parentElement) {
        var b = x.getBoundingClientRect();
        if (!sized(b)) continue;
        k++;
        if (b.width * b.height > area * 2.5) break;
        best = x;
      }
      return best;
    }
    function firstLine(el) {
      return (el.innerText || '').split('\n').map(function (s) { return s.trim(); }).filter(Boolean)[0] || '';
    }
    // The chart's title: the card's first line of text, else the nearest one
    // a little higher up (a title bar just outside the card), else its aria-label.
    function labelOf(card, e) {
      var t = firstLine(card);
      if (!t) {
        var c = card.getBoundingClientRect(), area = c.width * c.height, x = card.parentElement;
        for (var k = 0; k < 4 && x && x !== document.body && !t; x = x.parentElement) {
          var b = x.getBoundingClientRect();
          if (!sized(b)) continue;
          k++;
          if (b.width * b.height > area * 4) break;
          t = firstLine(x);
        }
      }
      if (!t) t = e.getAttribute('aria-label') || e.getAttribute('title') || '';
      return t.slice(0, 60) || null;
    }
    var areas = [], seen = [];
    for (var a = 0; a < drawn.length; a++) {
      var card = cardOf(drawn[a]);
      if (seen.some(function (s) { return s === card || s.contains(card) || card.contains(s); })) continue;
      seen.push(card);
      var b = card.getBoundingClientRect();
      var x0 = Math.max(0, b.left), y0 = Math.max(0, b.top), x1 = Math.min(vw, b.right), y1 = Math.min(vh, b.bottom);
      var on = x1 - x0 >= MIN && y1 - y0 >= MIN;
      areas.push({ label: labelOf(card, drawn[a]), on: on, card: card, x: x0, y: y0, w: x1 - x0, h: y1 - y0 });
    }
    var onScreen = areas.filter(function (r) { return r.on; });
    var shot = null, why = null;
    if (!onScreen.length) why = 'offscreen';
    else {
      var ux0 = Math.min.apply(null, onScreen.map(function (r) { return r.x; }));
      var uy0 = Math.min.apply(null, onScreen.map(function (r) { return r.y; }));
      var ux1 = Math.max.apply(null, onScreen.map(function (r) { return r.x + r.w; }));
      var uy1 = Math.max.apply(null, onScreen.map(function (r) { return r.y + r.h; }));
      if (onScreen.length > MAX_AREAS || (ux1 - ux0) * (uy1 - uy0) > MAX_SHARE * vw * vh) why = 'many';
      else if (opt && opt.hover && !(opt.target && onScreen.some(function (r) { return r.card.contains(opt.target); }))) why = 'hover';
      else {
        var sx0 = Math.max(0, ux0 - PAD), sy0 = Math.max(0, uy0 - PAD);
        shot = { x: sx0, y: sy0, w: Math.min(vw, ux1 + PAD) - sx0, h: Math.min(vh, uy1 + PAD) - sy0 };
      }
    }
    return {
      areas: areas.map(function (r) { return { label: r.label, on: r.on }; }),
      shot: shot,
      why: why,
    };
  },
})
