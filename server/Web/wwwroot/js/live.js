// The server's change stream (GET /api/live/stream, server-sent events), for the Live page. EventSource reconnects on its
// own after a dropped connection; the page hears "open", "changed" and "lost" so it can say whether it is live.

export function listen(url, page) {
  const source = new EventSource(url);
  source.onopen = () => page.invokeMethodAsync('Opened');
  source.onmessage = () => page.invokeMethodAsync('Changed');
  source.onerror = () => page.invokeMethodAsync('Lost');
  return { close: () => source.close() };
}
