// A native <dialog> as a modal for the Roster page's person editor: the browser traps focus, Escape closes it, and the
// page behind can't be used. The page hears "Closed" however it closes (Escape, the close button, the backdrop).

export function open(dialog, page) {
  if (!dialog.open) dialog.showModal();
  dialog.onclose = () => page.invokeMethodAsync('Closed');
  dialog.onclick = e => { if (e.target === dialog) dialog.close(); };   // a click on the backdrop
}

export function close(dialog) {
  if (dialog.open) dialog.close();
}
