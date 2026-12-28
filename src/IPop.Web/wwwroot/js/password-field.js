// PasswordInput.razor helper.
// Two things the browser does to a focused field whose type flips between password and text:
//  - it forgets the caret (Chromium drops it to the start a moment later), and
//  - it never fires the "change" event for what was typed so far (the value counts as already committed).
// The component takes a snapshot just before the toggle, commits the value itself when the page only listens
// for change, and puts the caret back right after.
window.ipopPw = {
  // snap(input) -> { start, end, value } when the input has focus, else null
  snap(input) {
    if (!input || document.activeElement !== input) return null;
    return { start: input.selectionStart ?? 0, end: input.selectionEnd ?? 0, value: input.value };
  },
  // restore(input, start, end): after the browser has finished its own reset
  restore(input, start, end) {
    setTimeout(() => {
      if (!input || document.activeElement !== input) return;
      try { input.setSelectionRange(start, end); } catch { /* a type that has no selection */ }
    }, 0);
  },
};
