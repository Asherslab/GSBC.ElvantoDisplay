// The wiki editor: puts text (a picture's or a page link's Markdown) where the cursor is in the Markdown box, and tells
// Blazor through the box's own input event, as if it had been typed.

export function insertAtCursor(box, text) {
  const start = box.selectionStart ?? box.value.length;
  const end = box.selectionEnd ?? start;
  // A picture goes on a line of its own; a link goes inline.
  const before = box.value.slice(0, start);
  const block = text.startsWith('![');
  const lead = block && before.length > 0 && !before.endsWith('\n\n') ? (before.endsWith('\n') ? '\n' : '\n\n') : '';
  const tail = block ? '\n\n' : '';
  box.focus();
  box.setRangeText(lead + text + tail, start, end, 'end');
  box.dispatchEvent(new Event('input', { bubbles: true }));
}
