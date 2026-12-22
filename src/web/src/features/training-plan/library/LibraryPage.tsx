import { useQuery } from '@tanstack/react-query';
import { Pencil, Plus } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { Button, LoadingStatus, PageHeader, SelectField } from '@/shared/ui';
import { fetchTemplates, type TemplateSport, type TemplateSummary, trainingPlanKeys } from '../data/trainingPlanApi';
import { WORKOUT_SPORTS, type WorkoutSport } from '../data/workoutDocument';
import { ErrorBox } from '../display/ErrorBox';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { TemplateEditor } from './TemplateEditor';

// Libreria allenamenti (REQ-033): elenco dei template con filtro per sport, creazione e modifica con l'editor degli step.

type View = { mode: 'list' } | { mode: 'edit'; id?: string };

/** Valore con la parzialità dichiarata: un totale parziale è «almeno …», mai presentato come completo. */
function Quantity({ value, partial }: { value: string | null; partial: boolean }) {
  const { t } = useTranslation();
  if (value === null) return <>{t('common.unavailable')}</>;
  return <>{partial ? t('trainingPlan.library.list.partial', { value }) : value}</>;
}

function TemplateRow({ template, onOpen }: { template: TemplateSummary; onOpen: () => void }) {
  const { t } = useTranslation();
  const format = useFormatters();
  return (
    <li className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-4 sm:flex-row sm:items-center sm:justify-between">
      <div className="min-w-0">
        <h3 className="text-base font-semibold break-words">{template.name}</h3>
        <p className="text-sm text-muted">
          {t(`trainingPlan.library.sports.${template.sport}`, { defaultValue: template.sport })}
          {' · '}
          <span>{t('trainingPlan.library.list.duration')}: </span>
          <Quantity value={format.duration(template.durationSeconds)} partial={template.durationPartial} />
          {' · '}
          <span>{t('trainingPlan.library.list.distance')}: </span>
          <Quantity value={format.distance(template.distanceMeters)} partial={template.distancePartial} />
        </p>
        {template.description ? <p className="mt-1 text-sm break-words">{template.description}</p> : null}
      </div>
      <Button variant="secondary" className="shrink-0 self-start sm:self-center" aria-label={t('trainingPlan.library.list.open', { name: template.name })} onClick={onOpen}>
        <Pencil aria-hidden="true" className="size-4" />
        {t('trainingPlan.library.list.openShort')}
      </Button>
    </li>
  );
}

export function LibraryPage() {
  const { t } = useTranslation();
  const [view, setView] = useState<View>({ mode: 'list' });
  const [sport, setSport] = useState<TemplateSport | ''>('');
  const newButton = useRef<HTMLButtonElement>(null);
  const returned = useRef(false);
  const notice = useNotice();

  // Tornando all'elenco da un template il focus va a «Nuovo template»: il pulsante «Apri» che si era usato non c'è più.
  // Dopo una cancellazione il focus va invece al messaggio di esito (`useNotice`).
  useEffect(() => {
    if (view.mode === 'list' && returned.current) {
      returned.current = false;
      newButton.current?.focus();
    }
  }, [view]);

  const query = useQuery({
    queryKey: trainingPlanKeys.templates(sport || undefined),
    queryFn: ({ signal }) => fetchTemplates(sport || undefined, signal),
    retry: false,
    enabled: view.mode === 'list',
  });

  return (
    <div className="min-w-0">
      <PageHeader title={t('trainingPlan.library.title')} description={t('trainingPlan.library.description')} />
      {view.mode === 'edit' ? (
        <TemplateEditor
          key={view.id ?? 'new'}
          templateId={view.id}
          defaultSport={(sport || 'run') as WorkoutSport}
          onClose={() => {
            returned.current = true;
            setView({ mode: 'list' });
          }}
          onDeleted={() => {
            notice.show('success', t('trainingPlan.library.delete.done'));
            setView({ mode: 'list' });
          }}
        />
      ) : (
        <div className="flex min-w-0 flex-col gap-4">
          <div className="flex min-w-0 flex-col gap-3 sm:flex-row sm:items-end sm:justify-between">
            <div className="sm:w-60">
              <SelectField label={t('trainingPlan.library.list.filter')} value={sport} onChange={(event) => setSport(event.target.value as TemplateSport | '')}>
                <option value="">{t('trainingPlan.library.list.allSports')}</option>
                {WORKOUT_SPORTS.map((value) => (
                  <option key={value} value={value}>
                    {t(`trainingPlan.library.sports.${value}`)}
                  </option>
                ))}
              </SelectField>
            </div>
            <Button ref={newButton} className="self-start" onClick={() => {
                notice.clear();
                setView({ mode: 'edit' });
              }}>
              <Plus aria-hidden="true" className="size-4" />
              {t('trainingPlan.library.list.new')}
            </Button>
          </div>
          <Notice controller={notice} />
          {query.data ? (
            query.data.items.length === 0 ? (
              <p className="text-muted">{t(sport ? 'trainingPlan.library.list.emptyFiltered' : 'trainingPlan.library.list.empty')}</p>
            ) : (
              <ul aria-label={t('trainingPlan.library.list.label')} className="m-0 flex min-w-0 list-none flex-col gap-3 p-0">
                {query.data.items.map((template) => (
                  <TemplateRow key={template.id} template={template} onOpen={() => {
                    notice.clear();
                    setView({ mode: 'edit', id: template.id });
                  }} />
                ))}
              </ul>
            )
          ) : query.isError ? (
            <ErrorBox actionLabel={t('trainingPlan.library.errors.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
              <p>{t('trainingPlan.library.errors.load')}</p>
            </ErrorBox>
          ) : (
            <LoadingStatus label={t('trainingPlan.library.list.loading')} />
          )}
        </div>
      )}
    </div>
  );
}
