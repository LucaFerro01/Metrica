import { Download } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { exportTemplateFit, type FitWarning, saveFile } from '../data/fitExport';
import type { SingleSport, WorkoutDocument } from '../data/workoutDocument';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { failureText } from './messages';

// Esportazione FIT (REQ-030, REQ-031; DEC-016). Un file per sport: nel multisport un pulsante per ogni segmento di sport, con `segment`
// = indice tra i soli segmenti di sport (le transizioni non contano). Gli avvisi di `X-Metrica-Export-Warnings` si dicono a parole.

interface Target {
  /** Indice per il servizio (da zero tra i soli segmenti di sport); assente per lo sport singolo. */
  segment: number | undefined;
  /** Numero del segmento nel documento (da uno, transizioni comprese), per il nome del pulsante. */
  position: number | undefined;
  sport: SingleSport;
}

function targets(document: WorkoutDocument): Target[] {
  if (document.sport !== 'multisport') return [{ segment: undefined, position: undefined, sport: document.sport }];
  const result: Target[] = [];
  (document.segments ?? []).forEach((segment, index) => {
    if (segment.type === 'sport') result.push({ segment: result.length, position: index + 1, sport: segment.sport });
  });
  return result;
}

export function ExportPanel({ templateId, document }: { templateId: string; document: WorkoutDocument }) {
  const { t } = useTranslation();
  const notice = useNotice();
  const [busy, setBusy] = useState<number | 'single' | null>(null);
  const [warnings, setWarnings] = useState<FitWarning[]>([]);
  const list = targets(document);
  const multisport = document.sport === 'multisport';

  const run = async (target: Target) => {
    setBusy(target.segment ?? 'single');
    setWarnings([]);
    notice.clear();
    const result = await exportTemplateFit(templateId, target.segment);
    setBusy(null);
    if (!result.ok) {
      notice.show('error', failureText(t, result.failure, 'export'));
      return;
    }
    saveFile(result.file);
    setWarnings(result.file.warnings);
    notice.show('success', t('trainingPlan.library.export.done', { filename: result.file.filename }));
  };

  return (
    <section aria-labelledby="library-export" className="flex min-w-0 flex-col gap-3">
      <h3 id="library-export" className="text-lg font-semibold">
        {t('trainingPlan.library.export.title')}
      </h3>
      <p className="text-sm text-muted">{t(multisport ? 'trainingPlan.library.export.helpMultisport' : 'trainingPlan.library.export.help')}</p>
      <div className="flex flex-wrap gap-2">
        {list.map((target) => (
          <Button
            key={target.segment ?? 'single'}
            variant="secondary"
            disabled={busy !== null}
            aria-busy={busy === (target.segment ?? 'single')}
            onClick={() => void run(target)}
          >
            <Download aria-hidden="true" className="size-4" />
            {multisport
              ? t('trainingPlan.library.export.segment', { number: target.position, sport: t(`trainingPlan.library.sports.${target.sport}`) })
              : t('trainingPlan.library.export.download')}
          </Button>
        ))}
      </div>
      <Notice controller={notice} />
      {warnings.length > 0 ? (
        <div role="note" className="min-w-0 rounded-lg border border-border bg-surface p-3 text-sm">
          <p className="font-medium">{t('trainingPlan.library.export.warningsTitle')}</p>
          <ul className="m-0 list-disc pl-5">
            {warnings.map((warning) => (
              <li key={warning}>{t(`trainingPlan.library.export.warnings.${warning}`)}</li>
            ))}
          </ul>
        </div>
      ) : null}
    </section>
  );
}
