// The NIKs the browser-test seeds know (19-0xxx staff, ME-1, ADM-1), as a pattern to prove they are NOT in a payload / on screen / in a link.
// A NIK is a standalone token. It must not be matched inside a longer hex/alphanumeric run, because a random GUID ("a1b2c319-0972-4abc-...")
// can contain "19-0972" by chance (about 1 GUID in 8,000): the group before the "-" always has hex characters in front of "19".
// So a hit needs a non-alphanumeric character (quote, space, "/", "=", "-", start of text) in front. A NIK glued to a letter or digit
// (e.g. "xx19-0100") is not caught, that is the one trade-off; every place the NIK is rendered today puts it behind a quote, a space or a slash.
const NIK_SHAPE = /(?<![0-9A-Za-z])(?:19-0\d{3}|ME-1|ADM-1)/;
module.exports = { NIK_SHAPE };
