import { useEffect, useRef, useState, type FormEvent, type KeyboardEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { formatDayLong } from '../data/dates';
import type { ActivityMatch } from '../data/trainingPlanApi';

// «Cambia» (o «Abbina un allenamento» senza abbinamento): la scelta, tra gli allenamenti dello stesso sport entro 3 giorni UTC dall'attività
// (quelli che il servizio ha dato come candidati, DEC-020), di quello a cui abbinare l'attività a mano. Esc e «Annulla» chiudono; il focus va
// alla prima opzione e, se non si è scelto nulla, vi torna con l'avviso.

type Candidate = ActivityMatch['candidates'][number];

interface ChoosePanelProps {
  candidates: readonly Candidate[];
  busy: boolean;
  /** Errore dell'ultima richiesta (già tradotto), mostrato dentro la scelta. */
  error: string | undefined;
  onChoose: (candidate: Candidate) => void;
  onCancel: () => void;
}

export function ChoosePanel({ candidates, busy, error, onChoose, onCancel }: ChoosePanelProps) {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  const first = useRef<HTMLInputElement>(null);
  const [selected, setSelected] = useState<string | undefined>();
  const [missing, setMissing] = useState(false);

  useEffect(() => {
    first.current?.focus();
  }, []);

  const submit = (event: FormEvent) => {
    event.preventDefault();
    const candidate = candidates.find((item) => item.entryId === selected);
    if (!candidate) {
      setMissing(true);
      first.current?.focus();
      return;
    }
    setMissing(false);
    onChoose(candidate);
  };
  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onCancel();
    }
  };

  return (
    <form noValidate onSubmit={submit} onKeyDown={onKeyDown} className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-3">
      <fieldset className="m-0 flex min-w-0 flex-col gap-2 border-0 p-0">
        <legend className="mb-2 text-sm font-medium">{t('trainingPlan.match.choose.legend')}</legend>
        {candidates.map((candidate, index) => (
          <label key={candidate.entryId} className="flex min-h-11 min-w-0 cursor-pointer items-start gap-3 rounded-lg border border-border bg-background p-3 has-[:checked]:border-accent">
            <input
              ref={index === 0 ? first : undefined}
              type="radio"
              name="match-candidate"
              value={candidate.entryId}
              checked={selected === candidate.entryId}
              onChange={() => {
                setSelected(candidate.entryId);
                setMissing(false);
              }}
              className="mt-1 size-4 shrink-0 accent-[var(--color-accent)]"
            />
            <span className="flex min-w-0 flex-col gap-0.5">
              <span className="text-sm font-semibold break-words">{candidate.title}</span>
              <span className="text-sm text-muted">
                {formatDayLong(candidate.day, locale)}
                {' · '}
                {candidate.score === null
                  ? t('trainingPlan.match.choose.noScore')
                  : t('trainingPlan.match.choose.score', { score: new Intl.NumberFormat(locale, { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(candidate.score) })}
              </span>
              {candidate.matchState === 'automatic' || candidate.matchState === 'manual' ? (
                <span className="text-sm text-muted">{t('trainingPlan.match.choose.alreadyMatched')}</span>
              ) : null}
            </span>
          </label>
        ))}
        {missing ? (
          <p role="alert" className="text-sm text-danger">
            {t('trainingPlan.match.choose.required')}
          </p>
        ) : null}
        {error ? (
          <p role="alert" className="text-sm text-danger">
            {error}
          </p>
        ) : null}
      </fieldset>
      <div className="flex flex-wrap gap-2">
        <Button type="submit" disabled={busy} aria-busy={busy}>
          {t('trainingPlan.match.choose.submit')}
        </Button>
        <Button variant="secondary" onClick={onCancel}>
          {t('trainingPlan.match.cancel')}
        </Button>
      </div>
    </form>
  );
}
