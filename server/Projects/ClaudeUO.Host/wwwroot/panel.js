// Shared by the panel pages.
const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

function ago(iso) {
  if (!iso) return "never";
  const s = (Date.now() - new Date(iso)) / 1000;
  if (s < 60) return "just now";
  if (s < 3600) return Math.round(s / 60) + " min ago";
  if (s < 86400) return Math.round(s / 3600) + " h ago";
  return new Date(iso).toLocaleString();
}

function upFor(seconds) {
  const d = Math.floor(seconds / 86400), h = Math.floor(seconds % 86400 / 3600), m = Math.floor(seconds % 3600 / 60);
  return d ? `${d} d ${h} h` : h ? `${h} h ${m} min` : `${m} min`;
}

async function getJson(url) {
  const r = await fetch(url);
  if (r.status === 401) { location.href = "/login"; throw new Error("signed out"); }
  return r.json();
}

// Actions carry the X-ClaudeUO header the server requires (a page on another site can't add it).
async function post(url) {
  const r = await fetch(url, { method: "POST", headers: { "X-ClaudeUO": "1" } });
  if (!r.ok && r.status !== 202) alert(`Didn't work: ${await r.text() || r.status}`);
  return r.ok;
}

function actionButton(text, cls, onClick) {
  const b = el("button", "btn" + (cls ? " " + cls : ""), text);
  b.onclick = async () => { b.disabled = true; await onClick(); b.disabled = false; };
  return b;
}

const shardUrl = (name, action) => `/api/shards/${encodeURIComponent(name)}/${action}`;
const isFailed = state => /gave up|refused|crashed/.test(state);

// Every page's menu says who is signed in.
const signedIn = document.getElementById("signedIn");
if (signedIn) getJson("/api/staff").then(s => { signedIn.textContent = `Signed in as ${s.me.username}`; });
