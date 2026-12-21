import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ArrowLeft, Save } from 'lucide-react';
import { type FormEvent, type RefObject, useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, cn, LoadingStatus, TextField } from '@/shared/ui';
import type { FieldProblem } from '../data/problems';
import {
  createTemplate,
  fetchTemplate,
  replaceTemplate,
  type TemplateDetail,
  TrainingPlanRequestError,
  trainingPlanKeys,
  type TemplateRequest,
} from '../data/trainingPlanApi';
import { emptyDocument, LIMITS, readDocument, type WorkoutDocument, type WorkoutSport } from '../data/workoutDocument';
import { ErrorBox } from '../display/ErrorBox';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { DeletePanel } from './DeletePanel';
import { DocumentEditing, SportField, StepsSection } from './DocumentEditing';
import { ExportPanel } from './ExportPanel';
import { IntensityPreview } from './IntensityPreview';
import { failureText, indexFieldErrors, isShownField } from './messages';
import { PlanPanel } from './PlanPanel';
import { TotalsPanel } from './TotalsPanel';

// Editor di un template (REQ-033): crea o modifica nome, descrizione, sport e step; salva con `If-Match` (409 → ricarica); con un
// template salvato mostra anteprima, totali, esportazione FIT e «Pianifica», che si riferiscono all'ULTIMA VERSIONE SALVATA.

interface TemplateEditorProps {
  /** Template da modificare; assente per uno nuovo. */
  templateId?: string;
  defaultSport: WorkoutSport;
  onClose: () => void;
  /** Il template è stato cancellato: la pagina torna all'elenco e lo dice. */
  onDeleted: () => void;
}

export function TemplateEditor({ templateId, defaultSport, onClose, onDeleted }: TemplateEditorProps) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const notice = useNotice();
  const [currentId, setCurrentId] = useState(templateId);
  const [conflict, setConflict] = useState(false);
  const [reloads, setReloads] = useState(0);
  // All'apertura dell'editor il focus va al titolo (una sola volta: i ricaricamenti dopo un salvataggio non lo rubano al messaggio).
  const focusTitleRef = useRef(true);

  const query = useQuery({
    queryKey: trainingPlanKeys.template(currentId ?? 'new'),
    queryFn: ({ signal }) => fetchTemplate(currentId ?? '', signal),
    enabled: currentId !== undefined,
    retry: false,
  });

  const back = (
    <Button variant="ghost" onClick={onClose} className="self-start">
      <ArrowLeft aria-hidden="true" className="size-4" />
      {t('trainingPlan.library.backToList')}
    </Button>
  );

  const reload = async () => {
    setConflict(false);
    notice.clear();
    await queryClient.invalidateQueries({ queryKey: trainingPlanKeys.template(currentId ?? 'new') });
    setReloads((count) => count + 1);
    notice.show('success', t('trainingPlan.library.conflict.reloaded'));
  };

  if (currentId !== undefined && query.data === undefined) {
    if (query.isError) {
      const notFound = query.error instanceof TrainingPlanRequestError && query.error.kind === 'not-found';
      return (
        <div className="flex min-w-0 flex-col gap-4">
          {back}
          <ErrorBox actionLabel={notFound ? undefined : t('trainingPlan.library.errors.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
            <p>{t(notFound ? 'trainingPlan.library.errors.templateNotFound' : 'trainingPlan.library.errors.load')}</p>
          </ErrorBox>
        </div>
      );
    }
    return (
      <div className="flex min-w-0 flex-col gap-4">
        <Notice controller={notice} />
        <LoadingStatus label={t('trainingPlan.library.editor.loading')} />
      </div>
    );
  }

  return (
    <div className="flex min-w-0 flex-col gap-6">
      {back}
      <Notice controller={notice} />
      {conflict ? (
        <ErrorBox actionLabel={t('trainingPlan.library.conflict.reload')} onAction={() => void reload()}>
          <p>{t('trainingPlan.library.conflict.message')}</p>
        </ErrorBox>
      ) : null}
      <EditorForm
        key={`${query.data?.id ?? 'new'}:${query.data?.version ?? 0}:${reloads}`}
        detail={query.data}
        focusTitleRef={focusTitleRef}
        defaultSport={defaultSport}
        onConflict={() => {
          notice.clear();
          setConflict(true);
        }}
        onSaved={(id, created) => {
          setConflict(false);
          setCurrentId(id);
          void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'templates'] });
          void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.template(id) });
          notice.show('success', t(created ? 'trainingPlan.library.editor.created' : 'trainingPlan.library.editor.saved'));
        }}
        onFailure={(text) => notice.show('error', text)}
        onDeleted={() => {
          void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'templates'] });
          queryClient.removeQueries({ queryKey: trainingPlanKeys.template(currentId ?? 'new') });
          onDeleted();
        }}
      />
    </div>
  );
}

interface EditorFormProps {
  detail: TemplateDetail | undefined;
  focusTitleRef: RefObject<boolean>;
  defaultSport: WorkoutSport;
  onConflict: () => void;
  onSaved: (id: string, created: boolean) => void;
  onFailure: (text: string) => void;
  onDeleted: () => void;
}

function EditorForm({ detail, focusTitleRef, defaultSport, onConflict, onSaved, onFailure, onDeleted }: EditorFormProps) {
  const { t } = useTranslation();
  const savedDocument = useMemo(() => (detail ? readDocument(detail.document) : undefined), [detail]);
  const [name, setName] = useState(detail?.name ?? '');
  const [description, setDescription] = useState(detail?.description ?? '');
  const [document_, setDocument] = useState<WorkoutDocument>(() => savedDocument ?? emptyDocument(defaultSport));
  const [fieldErrors, setFieldErrors] = useState<FieldProblem[]>([]);
  const [errorRound, setErrorRound] = useState(0);
  const [saving, setSaving] = useState(false);
  const formRef = useRef<HTMLFormElement>(null);
  const summaryRef = useRef<HTMLParagraphElement>(null);
  const titleRef = useRef<HTMLHeadingElement>(null);
  const descriptionId = useId();

  const initialJson = useMemo(
    () => JSON.stringify({ name: detail?.name ?? '', description: detail?.description ?? '', document: savedDocument ?? emptyDocument(defaultSport) }),
    [detail, savedDocument, defaultSport],
  );
  const dirty = JSON.stringify({ name, description, document: document_ }) !== initialJson;
  const errors = useMemo(() => indexFieldErrors(t, fieldErrors), [t, fieldErrors]);

  // Dopo un salvataggio fallito il focus va al primo campo non valido (dopo uno spostamento o una rimozione, `DocumentEditing`).
  useEffect(() => {
    if (focusTitleRef.current) {
      focusTitleRef.current = false;
      titleRef.current?.focus();
    }
  }, [focusTitleRef]);
  useEffect(() => {
    if (errorRound === 0) return;
    const invalid = formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]');
    (invalid ?? summaryRef.current)?.focus();
  }, [errorRound]);

  const clearErrors = useCallback(() => setFieldErrors((current) => (current.length === 0 ? current : [])), []);

  if (detail && !savedDocument) {
    return (
      <ErrorBox>
        <p>{t('trainingPlan.library.errors.unexpected')}</p>
      </ErrorBox>
    );
  }

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (saving) return;
    setSaving(true);
    setFieldErrors([]);
    const body: TemplateRequest = {
      name,
      sport: document_.sport,
      description: description.trim() === '' ? null : description,
      document: document_ as unknown as TemplateRequest['document'],
    };
    const result = detail ? await replaceTemplate(detail.id, detail.version, body) : await createTemplate(body);
    setSaving(false);
    if (result.ok) {
      onSaved(result.data.id, !detail);
      return;
    }
    const { failure } = result;
    if (failure.kind === 'problem' && failure.status === 409 && failure.code === 'version-conflict') {
      onConflict();
      return;
    }
    if (failure.kind === 'problem' && failure.status === 400 && failure.code === 'validation-failed' && failure.fields.length > 0) {
      setFieldErrors(failure.fields);
      setErrorRound((round) => round + 1);
      return;
    }
    onFailure(failureText(t, failure, 'save'));
  };

  const hasOrphans = fieldErrors.some((field) => !isShownField(field.field));

  return (
    <div className="flex min-w-0 flex-col gap-8">
      <DocumentEditing setDocument={setDocument} errors={errors} onEdit={clearErrors}>
        <form ref={formRef} onSubmit={(event) => void submit(event)} noValidate aria-labelledby="library-editor-title" className="flex min-w-0 flex-col gap-4">
          <h2
            ref={titleRef}
            id="library-editor-title"
            tabIndex={-1}
            className="text-xl font-semibold focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
          >
            {t(detail ? 'trainingPlan.library.editor.titleEdit' : 'trainingPlan.library.editor.titleNew')}
          </h2>
          <div className="grid min-w-0 gap-4 sm:grid-cols-2">
            <TextField
              label={t('trainingPlan.library.editor.name')}
              maxLength={LIMITS.maxNameLength}
              value={name}
              error={errors.get('name')}
              onChange={(event) => {
                clearErrors();
                setName(event.target.value);
              }}
            />
            <SportField document={document_} setDocument={setDocument} onEdit={clearErrors} error={errors.get('sport')} />
          </div>
          <div className="flex min-w-0 flex-col gap-1.5">
            <label htmlFor={descriptionId} className="text-sm font-medium">
              {t('trainingPlan.library.editor.description')}
            </label>
            <textarea
              id={descriptionId}
              rows={3}
              maxLength={LIMITS.maxDescriptionLength}
              value={description}
              aria-invalid={errors.get('description') ? true : undefined}
              aria-describedby={errors.get('description') ? `${descriptionId}-error` : undefined}
              onChange={(event) => {
                clearErrors();
                setDescription(event.target.value);
              }}
              className={cn(
                'min-h-11 w-full min-w-0 rounded-lg border bg-surface px-3 py-2 text-base text-foreground',
                'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
                errors.get('description') ? 'border-danger' : 'border-border',
              )}
            />
            {errors.get('description') ? (
              <p id={`${descriptionId}-error`} role="alert" className="text-sm text-danger">
                {errors.get('description')}
              </p>
            ) : null}
          </div>

          <StepsSection document={document_} setDocument={setDocument} onEdit={clearErrors} />
          {fieldErrors.length > 0 ? (
            <p ref={summaryRef} role="alert" tabIndex={-1} className="rounded-lg text-sm text-danger focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
              {t('trainingPlan.library.editor.invalid', { count: fieldErrors.length })}
              {hasOrphans ? ` ${t('trainingPlan.library.editor.invalidOther')}` : ''}
            </p>
          ) : null}
          <div className="flex flex-wrap items-center gap-3">
            <Button type="submit" disabled={saving} aria-busy={saving}>
              <Save aria-hidden="true" className="size-4" />
              {t('trainingPlan.library.editor.save')}
            </Button>
            {dirty ? <span className="text-sm text-muted">{t('trainingPlan.library.editor.unsaved')}</span> : null}
          </div>
        </form>
      </DocumentEditing>

      {detail && savedDocument ? (
        <div className="flex min-w-0 flex-col gap-8 border-t border-border pt-6">
          <h2 className="text-xl font-semibold">{t('trainingPlan.library.editor.savedVersion')}</h2>
          {dirty ? (
            <p role="note" className="text-sm text-muted">
              {t('trainingPlan.library.editor.savedVersionHint')}
            </p>
          ) : null}
          <IntensityPreview document={savedDocument} resolved={detail.resolved} />
          <TotalsPanel totals={detail.resolved.totals} analyticsAvailable={detail.analytics.available} />
          <ExportPanel templateId={detail.id} document={savedDocument} />
          <PlanPanel templateId={detail.id} />
          <DeletePanel detail={detail} onConflict={() => onFailure(t('trainingPlan.library.delete.conflict'))} onFailure={onFailure} onDeleted={onDeleted} />
        </div>
      ) : (
        <p role="note" className="rounded-lg border border-border bg-surface p-3 text-sm text-muted">
          {t('trainingPlan.library.editor.saveFirst')}
        </p>
      )}
    </div>
  );
}
