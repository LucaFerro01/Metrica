import { Download } from 'lucide-react';
import { type FormEvent, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { downloadBlob } from '../data/download';
import { checkExportRange, exportCalendarIcs } from '../data/icsExport';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { DayField } from './DayField';
import type { DayRange } from '../data/dates';
import { calendarFailureText } from './messages';

// Esportazione ICS (REQ-034): l'intervallo parte da quello visibile e si può cambiare, fino a 366 giorni (limite del servizio, che
// lo controlla comunque). Il file arriva dal client autenticato e si scarica da un URL locale liberato dopo qualche secondo.

export function IcsPanel({ range }: { range: DayRange }) {
  const { t } = useTranslation();
  const notice = useNotice();
  // L'intervallo scelto a mano resta anche cambiando periodo (come il messaggio di esito); finché non lo si tocca segue quello visibile.
  const [custom, setCustom] = useState<{ from: string; to: string } | null>(null);
  const from = custom?.from ?? range.from;
  const to = custom?.to ?? range.to;
  const [problem, setProblem] = useState<string | undefined>();
  const [busy, setBusy] = useState(false);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setProblem(undefined);
    notice.clear();
    const invalid = checkExportRange({ from, to });
    if (invalid) {
      setProblem(t(`trainingPlan.calendar.export.errors.${invalid}`));
      return;
    }
    setBusy(true);
    const result = await exportCalendarIcs({ from, to });
    setBusy(false);
    if (!result.ok) {
      notice.show('error', calendarFailureText(t, result.failure));
      return;
    }
    downloadBlob(result.file.blob, result.file.filename);
    notice.show('success', t('trainingPlan.calendar.export.done', { filename: result.file.filename }));
  };

  return (
    <section aria-labelledby="calendar-export" className="flex min-w-0 flex-col gap-3">
      <h2 id="calendar-export" className="text-lg font-semibold">
        {t('trainingPlan.calendar.export.title')}
      </h2>
      <p className="text-sm text-muted">{t('trainingPlan.calendar.export.help')}</p>
      <form noValidate onSubmit={(event) => void submit(event)} className="flex min-w-0 flex-col gap-3">
        <div className="grid min-w-0 gap-3 sm:max-w-lg sm:grid-cols-2">
          <DayField label={t('trainingPlan.calendar.export.from')} value={from} onChange={(value) => setCustom({ from: value, to })} />
          <DayField label={t('trainingPlan.calendar.export.to')} value={to} onChange={(value) => setCustom({ from, to: value })} />
        </div>
        {problem ? (
          <p role="alert" className="text-sm text-danger">
            {problem}
          </p>
        ) : null}
        <div>
          <Button type="submit" variant="secondary" disabled={busy} aria-busy={busy}>
            <Download aria-hidden="true" className="size-4" />
            {t('trainingPlan.calendar.export.action')}
          </Button>
        </div>
      </form>
      <Notice controller={notice} />
    </section>
  );
}
