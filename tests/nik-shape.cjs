// The NIKs the browser-test seeds know (19-0xxx staff, ME-1, ADM-1): findNik(text) returns the first one in the text, or undefined.
// A random GUID can contain "19-0972" by chance (about 1 in 8,000: the end of one group, then the start of the next), and that is not a NIK.
// So whole GUIDs (8-4-4-4-12 hex) are blanked out first, then the plain pattern runs with NO boundary rules: a NIK is still caught when it is
// glued to a letter or digit ("p19-0100.jpg", "NIK19-0100"), behind a JSON escape ("\u002719-0100", "\n19-0100") or URL-encoded ("%2219-0100").
// Blanking a GUID cannot hide a NIK that sits next to it: a GUID is exactly 8+4+4+4+12 hex, so the characters around it stay in the text.
const GUID = /[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}/gi;
const findNik = text => (String(text).replace(GUID, '<id>').match(/19-0\d{3}|ME-1|ADM-1/) || [])[0];
module.exports = { findNik };
