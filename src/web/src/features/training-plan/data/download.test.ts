import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { downloadBlob, REVOKE_DELAY_MS } from './download';

// Download di un file dal browser: un collegamento temporaneo a un URL locale dell'oggetto. L'URL si libera DOPO qualche secondo, non
// a 0 ms (T21, nota di revisione): alcuni browser (Firefox) leggono l'URL in modo asincrono e un revoke immediato annulla il download.

const clicks: { download: string; href: string }[] = [];

beforeEach(() => {
  vi.useFakeTimers();
  clicks.length = 0;
  vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:finto'), revokeObjectURL: vi.fn() }));
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    clicks.push({ download: this.download, href: this.href });
  });
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('downloadBlob', () => {
  it('avvia il download con il nome dato e non lascia collegamenti nella pagina', () => {
    downloadBlob(new Blob(['x']), 'metrica-calendario.ics');
    expect(clicks).toEqual([{ download: 'metrica-calendario.ics', href: 'blob:finto' }]);
    expect(document.querySelectorAll('a[download]')).toHaveLength(0);
  });

  it('libera l\'URL locale solo dopo qualche secondo, non subito', () => {
    expect(REVOKE_DELAY_MS).toBeGreaterThanOrEqual(1000);
    downloadBlob(new Blob(['x']), 'a.ics');
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    vi.advanceTimersByTime(0);
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    vi.advanceTimersByTime(999);
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    vi.advanceTimersByTime(REVOKE_DELAY_MS);
    expect(URL.revokeObjectURL).toHaveBeenCalledTimes(1);
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:finto');
  });
});
