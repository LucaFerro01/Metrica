import { trainingPlanClient } from '@/shared/api/client';
import { isValidDay, rangeLength } from './dates';
import { fieldProblems, problemCode } from './problems';
import type { DateRange, Failure } from './trainingPlanApi';

// Esportazione ICS del calendario (REQ-034). Il file arriva dal client autenticato (cookie di sessione e anti-CSRF come ogni altra
// chiamata): niente collegamenti diretti, niente token negli indirizzi. L'intervallo è in giorni UTC, estremi inclusi, di al massimo 366
// giorni: il servizio lo controlla, ma lo si controlla anche qui per non fare una richiesta destinata a fallire.

/** Giorni massimi dell'intervallo (estremi inclusi), come `CalendarService.MaxRangeDays` del servizio. */
export const MAX_EXPORT_DAYS = 366;
export const ICS_FALLBACK_NAME = 'metrica-calendario.ics';

export interface IcsFile {
  blob: Blob;
  filename: string;
}

export type IcsResult = { ok: true; file: IcsFile } | { ok: false; failure: Failure };

export type RangeProblem = 'invalid-query' | 'invalid-range' | 'range-too-large';

/** Problema dell'intervallo con lo stesso codice che darebbe il servizio, o `undefined` se va bene. */
export function checkExportRange({ from, to }: DateRange): RangeProblem | undefined {
  if (!isValidDay(from) || !isValidDay(to)) return 'invalid-query';
  if (from > to) return 'invalid-range';
  if (rangeLength({ from, to }) > MAX_EXPORT_DAYS) return 'range-too-large';
  return undefined;
}

/** Nome del file da `Content-Disposition` (`filename` o `filename*`); mai un percorso. */
function filenameOf(disposition: string | null): string {
  const star = disposition ? /filename\*\s*=\s*UTF-8''([^;]+)/i.exec(disposition) : null;
  let name: string | undefined;
  if (star?.[1]) {
    try {
      name = decodeURIComponent(star[1].trim());
    } catch {
      name = undefined;
    }
  }
  if (!name) name = disposition ? /filename\s*=\s*"([^"]+)"/i.exec(disposition)?.[1] : undefined;
  const clean = name
    ? Array.from(name)
        .filter((char) => char.charCodeAt(0) >= 32)
        .join('')
        .replace(/[\\/:*?"<>|]/g, '-')
        .replace(/^\.+/, '')
        .trim()
    : '';
  return clean === '' ? ICS_FALLBACK_NAME : clean;
}

/** Scarica l'ICS delle voci dell'intervallo. Non lancia: rete o problema con codice noto. */
export async function exportCalendarIcs(range: DateRange): Promise<IcsResult> {
  const problem = checkExportRange(range);
  if (problem) return { ok: false, failure: { kind: 'problem', status: 400, code: problem, fields: [] } };
  try {
    const { data, error, response } = await trainingPlanClient.GET('/calendar/export.ics', {
      params: { query: { from: range.from, to: range.to } },
      parseAs: 'blob',
    });
    if (!response.ok) {
      return { ok: false, failure: { kind: 'problem', status: response.status, code: problemCode(error), fields: fieldProblems(error) } };
    }
    return { ok: true, file: { blob: data as unknown as Blob, filename: filenameOf(response.headers.get('Content-Disposition')) } };
  } catch {
    return { ok: false, failure: { kind: 'network' } };
  }
}
