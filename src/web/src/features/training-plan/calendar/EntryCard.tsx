import { Copy, MoveRight, Pencil, Trash2 } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, cn } from '@/shared/ui';
import type { CalendarEntryItem } from '../data/trainingPlanApi';
import { EditEntryForm } from './EditEntryForm';
import { DeleteConfirm, DayForm } from './EntryForms';
import type { PrimaryStatus } from './entryStatus';
import { useAdherenceText, useStatusText } from './entryText';
import { usePlannedText } from './plannedText';

// Una voce del calendario (REQ-034): titolo, sport, stato (pianificato, svolto con abbinamento automatico o a mano, sciolto con il motivo,
// non svolto, non abbinabile), aderenza di volume se c'è un abbinamento, carico pianificato e le azioni Sposta, Copia, Modifica, Elimina.

type Action = 'move' | 'copy' | 'edit' | 'delete';

const STATUS_STYLE: Record<PrimaryStatus, string> = {
  planned: 'border-border text-foreground',
  missed: 'border-danger text-danger',
  notMatchable: 'border-border text-muted',
  matchedAutomatic: 'border-accent text-foreground',
  matchedManual: 'border-accent text-foreground',
};

interface EntryCardProps {
  entry: CalendarEntryItem;
  /** Esito positivo di un'azione: messaggio e, se è cambiato il giorno, quello di arrivo. */
  onSaved: (text: string, day?: string) => void;
  onReload: () => void;
}

export function EntryCard({ entry, onSaved, onReload }: EntryCardProps) {
  const { t } = useTranslation();
  const plannedText = usePlannedText();
  const adherenceText = useAdherenceText();
  const statusText = useStatusText();
  const headingId = useId();
  const panelId = useId();
  const [action, setAction] = useState<Action | null>(null);
  const triggers = useRef<Partial<Record<Action, HTMLButtonElement | null>>>({});
  const refocus = useRef<Action | null>(null);

  // Annullando, il focus torna al pulsante che aveva aperto il modulo.
  useEffect(() => {
    if (action === null && refocus.current) {
      triggers.current[refocus.current]?.focus();
      refocus.current = null;
    }
  }, [action]);

  const cancel = () => {
    refocus.current = action;
    setAction(null);
  };
  const reload = () => {
    setAction(null);
    onReload();
  };

  const status = statusText(entry);
  const adherence = adherenceText(entry.adherence);
  const matched = status.primary === 'matchedAutomatic' || status.primary === 'matchedManual';
  const sport = t(`trainingPlan.library.sports.${entry.sport}`, { defaultValue: entry.sport });
  // A esito positivo il modulo si chiude (la scheda può restare: una copia o una modifica non la fanno sparire) e il messaggio prende il focus.
  const done = (text: string, day?: string) => {
    setAction(null);
    onSaved(text, day);
  };
  const formProps = { entry, onCancel: cancel, onSaved: done, onReload: reload };

  const trigger = (name: Action, label: string, Icon: typeof Copy) => (
    <Button
      variant="secondary"
      className="px-3"
      ref={(element) => {
        triggers.current[name] = element;
      }}
      aria-expanded={action === name}
      aria-controls={action === name ? panelId : undefined}
      aria-label={t(`trainingPlan.calendar.actions.${name}Named`, { title: entry.title })}
      onClick={() => setAction(action === name ? null : name)}
    >
      <Icon aria-hidden="true" className="size-4 shrink-0" />
      {label}
    </Button>
  );

  return (
    <article aria-labelledby={headingId} data-entry-id={entry.id} className="flex min-w-0 flex-col gap-2 rounded-lg border border-border bg-background p-3">
      <h4 id={headingId} className="text-sm font-semibold break-words">
        {entry.title}
      </h4>
      <p className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 text-sm">
        <span className="text-muted">{sport}</span>
        <span className={cn('rounded-full border px-2 py-0.5 text-xs font-medium', STATUS_STYLE[status.primary])}>{status.primaryText}</span>
        {entry.editedByUser ? <span className="rounded-full border border-border px-2 py-0.5 text-xs text-muted">{t('trainingPlan.calendar.edited')}</span> : null}
      </p>
      {status.dissolvedText ? <p className="text-sm text-muted">{status.dissolvedText}</p> : null}
      {matched ? <p className="text-sm">{adherence ? t('trainingPlan.calendar.adherence.line', { value: adherence }) : t('trainingPlan.calendar.adherence.unavailable')}</p> : null}
      <p className="text-sm text-muted">{plannedText.line(entry.planned)}</p>
      <div className="flex min-w-0 flex-wrap gap-2">
        {trigger('move', t('trainingPlan.calendar.actions.move'), MoveRight)}
        {trigger('copy', t('trainingPlan.calendar.actions.copy'), Copy)}
        {trigger('edit', t('trainingPlan.calendar.actions.edit'), Pencil)}
        {trigger('delete', t('trainingPlan.calendar.actions.delete'), Trash2)}
      </div>
      {action ? (
        <div id={panelId} className="contents">
          {action === 'move' || action === 'copy' ? <DayForm key={action} mode={action} {...formProps} /> : null}
          {action === 'edit' ? <EditEntryForm {...formProps} /> : null}
          {action === 'delete' ? <DeleteConfirm {...formProps} /> : null}
        </div>
      ) : null}
    </article>
  );
}
