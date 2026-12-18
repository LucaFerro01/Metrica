import { afterEach, describe, expect, it, vi } from 'vitest';
import { filenameFrom, parseWarnings, saveFile } from './fitExport';

describe('intestazioni dell\'esportazione FIT', () => {
  it('legge gli avvisi come codici noti, senza doppioni; un codice nuovo diventa generico', () => {
    expect(parseWarnings(null)).toEqual([]);
    expect(parseWarnings('')).toEqual([]);
    expect(parseWarnings('thresholds-missing,unresolved-target')).toEqual(['thresholds-missing', 'unresolved-target']);
    expect(parseWarnings(' unresolved-target , unresolved-target ,analytics-unavailable')).toEqual(['unresolved-target', 'analytics-unavailable']);
    expect(parseWarnings('qualcosa-di-nuovo,altro-nuovo')).toEqual(['unknown']);
  });

  it('prende il nome del file da `filename*` UTF-8 (prima scelta) o da `filename`', () => {
    expect(filenameFrom('attachment; filename="corsa-lunga.fit"; filename*=UTF-8\'\'corsa-lunga.fit')).toBe('corsa-lunga.fit');
    expect(filenameFrom('attachment; filename="workout.fit"; filename*=UTF-8\'\'Perch%C3%A9-3.fit')).toBe('Perché-3.fit');
    expect(filenameFrom('attachment; filename="solo-ascii.fit"')).toBe('solo-ascii.fit');
  });

  it('non lascia mai passare un percorso e ripiega su un nome fisso', () => {
    expect(filenameFrom(null)).toBe('workout.fit');
    expect(filenameFrom('attachment')).toBe('workout.fit');
    expect(filenameFrom('attachment; filename="../../x.fit"')).not.toMatch(/[\\/]/);
    expect(filenameFrom("attachment; filename*=UTF-8''%2E%2E%2Fx.fit")).not.toMatch(/[\\/]/);
    expect(filenameFrom("attachment; filename*=UTF-8''%E0%A4%A")).toBe('workout.fit');
  });
});

describe('saveFile', () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it('non libera l\'URL locale subito (0 ms) ma dopo qualche secondo', () => {
    vi.useFakeTimers();
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:finto'), revokeObjectURL: vi.fn() }));
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    saveFile({ blob: new Blob(['x']), filename: 'a.fit', warnings: [] });
    vi.advanceTimersByTime(0);
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    vi.advanceTimersByTime(10_000);
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:finto');
  });
});
