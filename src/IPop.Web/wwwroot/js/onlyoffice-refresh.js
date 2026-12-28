// ONLYOFFICE config tokens expire after 24 h (OnlyOfficeEndpoints.ConfigTokenLifetime). An editor tab left open
// longer asks the host for a fresh config through events.onRequestRefreshFile; without an answer it shows
// "The document security token is not correctly formed" and stops saving (PR #24 review note).
// Wraps ipop.initOnlyOffice so ipop.js does not grow: it adds the event, then calls the original.
(function (root) {
  'use strict';

  /** The onRequestRefreshFile handler: ask Blazor for a new config and hand it to the running editor. */
  function refreshHandler(getEditor, dotNetHelper) {
    return async function () {
      const editor = getEditor();
      if (!editor || typeof editor.refreshFile !== 'function') return false;
      let cfg = null;
      try { cfg = await dotNetHelper.invokeMethodAsync('RefreshEditorConfig'); } catch { return false; }
      if (!cfg) return false;
      const next = Object.assign({}, cfg);
      delete next.serverUrl;   // browser-only field, not part of the editor config
      try { editor.refreshFile(next); return true; } catch { return false; }
    };
  }

  function install(ipop) {
    if (!ipop || typeof ipop.initOnlyOffice !== 'function' || ipop.initOnlyOffice.refreshAware) return;
    const original = ipop.initOnlyOffice;
    const wrapped = function (placeholderId, serverUrl, config, dotNetHelper, isPhone) {
      if (dotNetHelper && config) {
        config.events = config.events || {};
        config.events.onRequestRefreshFile = refreshHandler(() => ipop._onlyOfficeInstances && ipop._onlyOfficeInstances[placeholderId], dotNetHelper);
      }
      return original.call(this, placeholderId, serverUrl, config, dotNetHelper, isPhone);
    };
    wrapped.refreshAware = true;
    ipop.initOnlyOffice = wrapped;
  }

  const api = { refreshHandler, install };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  if (root && root.ipop) install(root.ipop);
})(typeof window !== 'undefined' ? window : globalThis);
