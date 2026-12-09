// Dragging people onto positions on the Roster page's "Who does what". Blazor can't set a drag's data, and Firefox
// won't start a drag without some: every drag that starts inside the pane gets an empty one.

export function allow(pane) {
  pane.addEventListener('dragstart', e => {
    try {
      e.dataTransfer.setData('text/plain', '');
      e.dataTransfer.effectAllowed = 'copy';
    } catch { /* an old browser: dragging may not work there, tapping does */ }
  });
}
