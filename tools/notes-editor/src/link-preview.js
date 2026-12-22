// The one way Notes asks for a link preview. The address travels in a query string, which proxies log, and a meeting link
// carries its passcode in the fragment (/calls/j/{id}#p=…). So the fragment is dropped, and an iPop meeting link (any host,
// any letter case, escaped or not) is never sent at all. Only the request changes: what a page or board stores, and what
// opens on click, stays the pasted link. Same rule as Chat (LinkPrivacy, PR #176).

const unescape = s => s.replace(/%([0-9a-f]{2})/gi, (_, hex) => String.fromCharCode(parseInt(hex, 16)));
function isMeetingLink(url) {
  let u; try { u = new URL(url); } catch { return false; }
  return /^https?:$/.test(u.protocol) && /^\/+calls\/+j\//i.test(unescape(u.pathname));
}

/// The request path for a link's preview, or null when the link must not be sent.
export function previewPath(url) {
  const text = String(url || '').trim();
  if (isMeetingLink(text)) return null;
  const bare = text.split('#')[0];
  return bare ? `/api/link-preview?url=${encodeURIComponent(bare)}` : null;
}

/// Whiteboard web link cards: the same preview service as Chat (title, site, picture). Internal iPop links come back without a fetch.
export function createDrawLinkPreview(api) {
  return async url => {
    const path = previewPath(url);
    if (!path) return null;
    const r = await api(path);
    if (r.status !== 200) return null;
    const p = await r.json();
    return { title: p.title || p.internal?.title || null, site: p.siteName || (p.kind === 'internal' ? 'iPop' : null), image: p.image || null };
  };
}
