// Mail settings › Display › Maintenance: put the three Mail panes back to their default widths from the settings page.
// The panes (js/mail-layout.js) only bind on /mail, so this writes the same per-user key they read when /mail opens.
export function resetPanes(nik) {
  const L = window.ipopMailLayout;
  const store = window.ipopUserStore;
  if (!L || !store || !nik) return false;
  L.save(store, nik, L.reset(L.load(store, nik)));
  return true;
}
