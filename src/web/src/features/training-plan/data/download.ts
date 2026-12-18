// Download di un file dal browser: un collegamento temporaneo a un URL locale dell'oggetto, cliccato da codice e subito tolto. L'URL
// locale si libera DOPO qualche secondo e non a 0 ms: alcuni browser (Firefox) leggono l'URL in modo asincrono e un `revokeObjectURL`
// immediato può annullare il download (T21, nota di revisione).

/** Attesa prima di liberare l'URL locale: abbastanza per far partire il download, poco per non tenere il file in memoria. */
export const REVOKE_DELAY_MS = 10_000;

export function downloadBlob(blob: Blob, filename: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), REVOKE_DELAY_MS);
}
