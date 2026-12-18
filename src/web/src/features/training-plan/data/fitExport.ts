import { trainingPlanClient } from '@/shared/api/client';
import { fieldProblems, problemCode } from './problems';
import type { Failure } from './trainingPlanApi';

// Esportazione FIT workout (REQ-030, REQ-031; DEC-016). Il file arriva dal client autenticato (cookie di sessione e anti-CSRF come ogni
// altra chiamata): niente collegamenti diretti, niente token negli indirizzi. Un allenamento multisport si scarica un segmento di sport
// alla volta (`segment` = indice da zero tra i soli segmenti di sport). Gli avvisi arrivano in `X-Metrica-Export-Warnings` come codici.

export const KNOWN_WARNINGS = ['unresolved-target', 'thresholds-missing', 'analytics-unavailable'] as const;
export type FitWarning = (typeof KNOWN_WARNINGS)[number] | 'unknown';

export interface FitFile {
  blob: Blob;
  filename: string;
  warnings: FitWarning[];
}

export type FitResult = { ok: true; file: FitFile } | { ok: false; failure: Failure };

/** Codici dell'intestazione degli avvisi: solo quelli noti, ciascuno una volta; un codice nuovo diventa `unknown` (testo generico). */
export function parseWarnings(header: string | null): FitWarning[] {
  if (!header) return [];
  const found = new Set<FitWarning>();
  for (const part of header.split(',')) {
    const code = part.trim();
    if (code === '') continue;
    found.add((KNOWN_WARNINGS as readonly string[]).includes(code) ? (code as FitWarning) : 'unknown');
  }
  return [...found];
}

/** Nome del file da `Content-Disposition` (`filename*` UTF-8 se c'è, altrimenti `filename`); mai un percorso. */
export function filenameFrom(disposition: string | null, fallback = 'workout.fit'): string {
  let name: string | undefined;
  const star = disposition ? /filename\*\s*=\s*UTF-8''([^;]+)/i.exec(disposition) : null;
  if (star?.[1]) {
    try {
      name = decodeURIComponent(star[1].trim());
    } catch {
      name = undefined;
    }
  }
  if (!name) name = disposition ? /filename\s*=\s*"([^"]+)"/i.exec(disposition)?.[1] : undefined;
  const printable = name ? Array.from(name).filter((char) => char.charCodeAt(0) >= 32).join('') : undefined;
  const clean = printable?.replace(/[\\/:*?"<>|]/g, '-').replace(/^\.+/, '').trim();
  return clean ? clean : fallback;
}

/** Scarica il FIT di un template (`segment` solo per un multisport). Non lancia: rete o problema con codice noto. */
export async function exportTemplateFit(id: string, segment?: number): Promise<FitResult> {
  try {
    const { data, error, response } = await trainingPlanClient.GET('/templates/{id}/export.fit', {
      params: { path: { id }, query: segment === undefined ? {} : { segment } },
      parseAs: 'blob',
    });
    if (!response.ok) {
      return { ok: false, failure: { kind: 'problem', status: response.status, code: problemCode(error), fields: fieldProblems(error) } };
    }
    return {
      ok: true,
      file: {
        blob: data as unknown as Blob,
        filename: filenameFrom(response.headers.get('Content-Disposition')),
        warnings: parseWarnings(response.headers.get('X-Metrica-Export-Warnings')),
      },
    };
  } catch {
    return { ok: false, failure: { kind: 'network' } };
  }
}

/** Fa scaricare il file dal browser (collegamento temporaneo a un URL locale dell'oggetto). */
export function saveFile(file: FitFile): void {
  const url = URL.createObjectURL(file.blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = file.filename;
  link.hidden = true;
  document.body.append(link);
  link.click();
  link.remove();
  // Il download è già partito: l'URL locale si libera subito dopo.
  setTimeout(() => URL.revokeObjectURL(url), 0);
}
