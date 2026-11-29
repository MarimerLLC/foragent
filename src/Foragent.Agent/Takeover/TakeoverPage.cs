using System.Net;

namespace Foragent.Agent.Takeover;

/// <summary>
/// The self-contained takeover page: a canvas showing Foragent's browser,
/// the reason and host, and the two buttons. Inline script and style run
/// under a per-response CSP nonce; nothing is loaded from elsewhere. The
/// reason comes from the planner (and so, indirectly, from page content) and
/// is HTML-encoded.
/// </summary>
internal static class TakeoverPage
{
    public static string Render(string reason, string host, string nonce)
    {
        var r = WebUtility.HtmlEncode(reason);
        var h = WebUtility.HtmlEncode(string.IsNullOrEmpty(host) ? "the page" : host);
        var n = WebUtility.HtmlEncode(nonce);
        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="no-referrer">
            <title>Foragent takeover</title>
            <style nonce="{{n}}">
              :root { color-scheme: light dark; --bg: #f6f6f4; --fg: #1d1d1b; --muted: #5f5f5a; --line: #d6d6d0; --accent: #1f5fbf; }
              @media (prefers-color-scheme: dark) { :root { --bg: #18181a; --fg: #ececea; --muted: #a3a39d; --line: #34343a; --accent: #6ea2f2; } }
              * { box-sizing: border-box; }
              body { margin: 0; background: var(--bg); color: var(--fg); font: 15px/1.45 system-ui, sans-serif; }
              header { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; justify-content: space-between; padding: 12px 16px; border-bottom: 1px solid var(--line); }
              .what { min-width: 0; }
              .what strong { display: block; }
              .what span { color: var(--muted); font-size: 13px; }
              .actions { display: flex; gap: 8px; }
              button { font: inherit; padding: 8px 14px; border-radius: 6px; border: 1px solid var(--line); background: transparent; color: var(--fg); cursor: pointer; }
              button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
              button:disabled { opacity: .5; cursor: default; }
              main { padding: 12px 16px; }
              #status { color: var(--muted); font-size: 13px; margin: 0 0 8px; }
              canvas { display: block; max-width: 100%; height: auto; border: 1px solid var(--line); outline: none; background: #fff; cursor: default; touch-action: none; }
              canvas:focus { border-color: var(--accent); }
            </style>
            </head>
            <body>
            <header>
              <div class="what">
                <strong>{{r}}</strong>
                <span>Foragent's browser on {{h}}. Click the page, then type. Never share this link.</span>
              </div>
              <div class="actions">
                <button id="cancel" type="button">I can't do this</button>
                <button id="done" class="primary" type="button">Done</button>
              </div>
            </header>
            <main>
              <p id="status">Connecting…</p>
              <canvas id="view" width="1280" height="800" tabindex="0" aria-label="Live view of Foragent's browser"></canvas>
            </main>
            <script nonce="{{n}}">
            (() => {
              const base = location.pathname.replace(/\/+$/, '');
              const canvas = document.getElementById('view');
              const ctx = canvas.getContext('2d');
              const status = document.getElementById('status');
              const buttons = [document.getElementById('done'), document.getElementById('cancel')];
              let dw = 1280, dh = 800, finished = false, pendingMove = null;
              let ws = null;
              const send = (m) => { if (ws && ws.readyState === 1) ws.send(JSON.stringify(m)); };
              const connect = () => {
                ws = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + base + '/ws');
                ws.binaryType = 'blob';
                ws.onopen = () => { status.textContent = 'Connected. Finish the step, then press Done.'; };
                ws.onclose = () => { if (!finished) status.textContent = 'This takeover has ended or the connection closed.'; buttons.forEach(b => b.disabled = true); };
                ws.onmessage = async (ev) => {
                  if (typeof ev.data === 'string') { const m = JSON.parse(ev.data); if (m.w) { dw = m.w; dh = m.h; } return; }
                  const bmp = await createImageBitmap(ev.data);
                  if (canvas.width !== bmp.width || canvas.height !== bmp.height) { canvas.width = bmp.width; canvas.height = bmp.height; }
                  ctx.drawImage(bmp, 0, 0);
                  bmp.close();
                };
              };
              // Claim the takeover for this browser first. Only a browser that
              // runs this script claims it, never a scanner that fetches the link.
              buttons.forEach(b => b.disabled = true);
              fetch(base + '/claim', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}', credentials: 'same-origin' })
                .then((res) => {
                  if (res.status === 410) { status.textContent = 'This takeover link was already opened in another browser.'; return; }
                  if (!res.ok) { status.textContent = 'This takeover has ended.'; return; }
                  buttons.forEach(b => b.disabled = false);
                  connect();
                })
                .catch(() => { status.textContent = 'Could not reach Foragent.'; });
              const pos = (e) => { const r = canvas.getBoundingClientRect(); return { x: (e.clientX - r.left) * dw / r.width, y: (e.clientY - r.top) * dh / r.height }; };
              const btn = (e) => e.button === 2 ? 'right' : e.button === 1 ? 'middle' : 'left';
              // Position first, and focus without scrolling: a scroll would move the canvas under the pointer.
              canvas.addEventListener('mousedown', (e) => { e.preventDefault(); const p = pos(e); canvas.focus({ preventScroll: true }); send({ t: 'mouse', a: 'down', x: p.x, y: p.y, b: btn(e), c: e.detail || 1 }); });
              canvas.addEventListener('mouseup', (e) => { e.preventDefault(); const p = pos(e); send({ t: 'mouse', a: 'up', x: p.x, y: p.y, b: btn(e), c: e.detail || 1 }); });
              canvas.addEventListener('mousemove', (e) => {
                const first = pendingMove === null; pendingMove = pos(e);
                if (first) requestAnimationFrame(() => { send({ t: 'mouse', a: 'move', x: pendingMove.x, y: pendingMove.y }); pendingMove = null; });
              });
              canvas.addEventListener('contextmenu', (e) => e.preventDefault());
              canvas.addEventListener('wheel', (e) => { e.preventDefault(); send({ t: 'wheel', dx: e.deltaX, dy: e.deltaY }); }, { passive: false });
              canvas.addEventListener('keydown', (e) => {
                if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'v') return; // let the paste event carry the text
                e.preventDefault();
                if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) send({ t: 'text', s: e.key });
                else send({ t: 'key', a: 'down', k: e.key });
              });
              canvas.addEventListener('keyup', (e) => { if (e.key.length !== 1 || e.ctrlKey || e.metaKey || e.altKey) { e.preventDefault(); send({ t: 'key', a: 'up', k: e.key }); } });
              document.addEventListener('paste', (e) => { if (document.activeElement !== canvas) return; e.preventDefault(); const s = e.clipboardData.getData('text'); if (s) send({ t: 'text', s }); });
              const finish = async (outcome) => {
                buttons.forEach(b => b.disabled = true);
                try {
                  const res = await fetch(base + '/complete', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ outcome }), credentials: 'same-origin' });
                  if (!res.ok) throw new Error(String(res.status));
                  finished = true;
                  status.textContent = outcome === 'done' ? 'Thanks — Foragent is continuing. You can close this tab.' : 'Foragent will stop this task. You can close this tab.';
                  if (ws) ws.close();
                } catch { status.textContent = 'Could not reach Foragent. The takeover may have ended.'; }
              };
              document.getElementById('done').addEventListener('click', () => finish('done'));
              document.getElementById('cancel').addEventListener('click', () => finish('cancel'));
            })();
            </script>
            </body>
            </html>
            """;
    }
}
