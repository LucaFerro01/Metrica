import { type ReactNode, useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, SelectField } from '@/shared/ui';
import { editNodes, editSegments } from '../data/documentOps';
import { changeResetsSteps, changeSport, documentStepCount, isStarterDocument, LIMITS, WORKOUT_SPORTS, type WorkoutDocument, type WorkoutNode, type WorkoutSport } from '../data/workoutDocument';
import { EditorContext, type EditorContextValue, type ErrorIndex } from './editorContext';
import { SegmentsEditor } from './SegmentsEditor';
import { NodeListEditor } from './StepEditor';

// Parti dell'editor del documento di un allenamento riusate da chi lo modifica: l'editor di un template (Libreria) e la modifica degli step
// di una voce di calendario (REQ-010). `DocumentEditing` fornisce il contesto (errori per campo, modifica, focus dopo uno spostamento o una
// rimozione, annunci agli screen reader); `SportField` e `StepsSection` sono i controlli del documento. Il chiamante tiene lo stato del
// documento e gli errori del servizio.

export type SetDocument = (update: (current: WorkoutDocument) => WorkoutDocument) => void;

interface DocumentEditingProps {
  setDocument: SetDocument;
  /** Errori per campo già tradotti, per percorso del servizio. */
  errors: ErrorIndex;
  /** Chiamata a ogni modifica: il chiamante toglie gli errori ormai superati. */
  onEdit: () => void;
  children: ReactNode;
}

export function DocumentEditing({ setDocument, errors, onEdit, children }: DocumentEditingProps) {
  const container = useRef<HTMLDivElement>(null);
  const pendingFocus = useRef<string | null>(null);
  const [announcement, setAnnouncement] = useState('');

  // Dopo uno spostamento o una rimozione il focus va all'elemento indicato (cercato solo qui dentro: più moduli possono essere aperti).
  useEffect(() => {
    if (pendingFocus.current) {
      const id = pendingFocus.current;
      pendingFocus.current = null;
      container.current?.querySelector<HTMLElement>(`[id="${id}"]`)?.focus();
    }
  });

  const context = useMemo<EditorContextValue>(
    () => ({
      errors,
      edit: (segment: number | undefined, change: (nodes: WorkoutNode[]) => WorkoutNode[]) => {
        onEdit();
        setDocument((current) => editNodes(current, segment, change));
      },
      focusLater: (id: string) => {
        pendingFocus.current = id;
      },
      announce: setAnnouncement,
    }),
    [errors, onEdit, setDocument],
  );

  return (
    <EditorContext.Provider value={context}>
      <div ref={container} className="contents">
        {children}
        <p role="status" aria-live="polite" className="sr-only">
          {announcement}
        </p>
      </div>
    </EditorContext.Provider>
  );
}

interface SportFieldProps {
  document: WorkoutDocument;
  setDocument: SetDocument;
  onEdit: () => void;
  error?: string;
}

/**
 * Sport del documento: cambiarlo tra sport singoli tiene gli step; da e verso il multisport li sostituisce con quelli di partenza, e se ce
 * n'erano di scritti prima lo si chiede (con «Mantieni gli step» come azione sicura, che parte col focus).
 */
export function SportField({ document, setDocument, onEdit, error }: SportFieldProps) {
  const { t } = useTranslation();
  const select = useRef<HTMLSelectElement>(null);
  const keep = useRef<HTMLButtonElement>(null);
  const restoreFocus = useRef(false);
  const [pending, setPending] = useState<WorkoutSport | null>(null);
  const titleId = useId();

  useEffect(() => {
    if (pending) keep.current?.focus();
    else if (restoreFocus.current) {
      restoreFocus.current = false;
      select.current?.focus();
    }
  }, [pending]);

  const apply = (sport: WorkoutSport) => {
    onEdit();
    setDocument((current) => changeSport(current, sport));
  };
  const close = () => {
    restoreFocus.current = true;
    setPending(null);
  };

  return (
    <div className="flex min-w-0 flex-col gap-3">
      <SelectField
        ref={select}
        label={t('trainingPlan.library.editor.sport')}
        value={document.sport}
        error={error}
        onChange={(event) => {
          const sport = event.target.value as WorkoutSport;
          if (changeResetsSteps(document, sport) && !isStarterDocument(document)) setPending(sport);
          else apply(sport);
        }}
      >
        {WORKOUT_SPORTS.map((sport) => (
          <option key={sport} value={sport}>
            {t(`trainingPlan.library.sports.${sport}`)}
          </option>
        ))}
      </SelectField>
      {pending ? (
        <div
          role="group"
          aria-labelledby={titleId}
          onKeyDown={(event) => {
            if (event.key === 'Escape') {
              event.stopPropagation();
              close();
            }
          }}
          className="flex min-w-0 flex-col gap-2 rounded-lg border border-border bg-background p-3"
        >
          <p id={titleId} className="text-sm font-medium">
            {t('trainingPlan.library.editor.sportChange.title')}
          </p>
          <p className="text-sm">{t('trainingPlan.library.editor.sportChange.message')}</p>
          <div className="flex flex-wrap gap-2">
            <Button
              variant="secondary"
              onClick={() => {
                apply(pending);
                close();
              }}
            >
              {t('trainingPlan.library.editor.sportChange.confirm')}
            </Button>
            <Button ref={keep} variant="secondary" onClick={close}>
              {t('trainingPlan.library.editor.sportChange.cancel')}
            </Button>
          </div>
        </div>
      ) : null}
    </div>
  );
}

interface StepsSectionProps {
  document: WorkoutDocument;
  setDocument: SetDocument;
  onEdit: () => void;
  /** Livello dell'intestazione «Step» / «Segmenti» (3 nella Libreria, 5 dentro la scheda di una voce). */
  headingLevel?: 3 | 5;
}

export function StepsSection({ document, setDocument, onEdit, headingLevel = 3 }: StepsSectionProps) {
  const { t } = useTranslation();
  const multisport = document.sport === 'multisport';
  const Heading = `h${headingLevel}` as 'h3' | 'h5';
  const changeSegments = useCallback(
    (change: Parameters<typeof editSegments>[1]) => {
      onEdit();
      setDocument((current) => editSegments(current, change));
    },
    [onEdit, setDocument],
  );
  return (
    <>
      <Heading className="text-lg font-semibold">{t(multisport ? 'trainingPlan.library.editor.segments' : 'trainingPlan.library.editor.steps')}</Heading>
      <p className="text-sm text-muted">{t('trainingPlan.library.editor.stepCount', { current: documentStepCount(document), max: LIMITS.maxSteps })}</p>
      {multisport ? (
        <SegmentsEditor segments={document.segments ?? []} onChange={changeSegments} />
      ) : (
        <NodeListEditor nodes={document.nodes ?? []} parent={[]} segment={undefined} sport={document.sport === 'multisport' ? 'run' : document.sport} />
      )}
    </>
  );
}
