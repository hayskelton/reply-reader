// Chrome also serializes this function into a fresh isolated world to identify a document.
// Keep its URL rules inside the function so that probe has no external dependencies.
function classifyReplyReaderRoute(address = location.href) {
  let url;
  try { url = new URL(address); } catch { return null; }
  if (url.protocol !== 'https:' && url.protocol !== 'http:') return null;

  const host = url.hostname, path = url.pathname;
  if (url.protocol === 'https:') {
    if (host === 'mail.google.com') return {source:'gmail', draft:false};
    if (host === 'docs.google.com' && /^\/document\/(?:u\/\d+\/)?d\/(?!e\/)[\w-]+\/(?:edit|view|preview)\/?$/.test(path))
      return {source:'docs', draft:false};
    const cloud = host.endsWith('.atlassian.net');
    if (cloud) {
      if (/^\/wiki\/spaces\/[^/]+\/pages\/edit-v2\/[1-9]\d*\/?$/.test(path))
        return {source:'confluence', draft:true};
      if (/^\/wiki\/spaces\/[^/]+\/(?:pages|blog|live)\/[1-9]\d*(?:\/[^/]+)?\/?$/.test(path) ||
          (path === '/wiki/pages/viewpage.action' && /^[1-9]\d*$/.test(url.searchParams.get('pageId') || '')))
        return {source:'confluence', draft:false};
    }
    if (cloud && /^\/(browse|jira|issues|secure)\//.test(path))
      return {source:'jira', draft:false};
    // Workspace indexes can reuse article markup from their document view.
    if (cloud || host === 'docs.google.com')
      return {source:'web', draft:false, selectionOnly:true};
  }
  return {source:'web', draft:false};
}
