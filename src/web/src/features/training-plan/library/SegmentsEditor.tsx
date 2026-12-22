import { ArrowDown, ArrowUp, Plus, Timer, Trash2 } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { Button, cn, SelectField } from '@/shared/ui';
import { swap } from '../data/documentOps';
import { newStep, SINGLE_SPORTS, type SingleSport, type WorkoutSegment } from '../data/workoutDocument';
import { useEditor } from './editorContext';
import { NodeListEditor } from './StepEditor';
import { NumberField } from './NumberField';

// Segmenti del multisport (DEC-016): segmenti di sport, ciascuno con i propri step, separati da transizioni a durata fissa. Ordine con
// pulsanti «su/giù». Serve almeno due segmenti di sport (lo dice il servizio).

const segmentId = (index: number) => `segment-${index}`;

interface SegmentsEditorProps {
  segments: readonly WorkoutSegment[];
  onChange: (change: (segments: WorkoutSegment[]) => WorkoutSegment[]) => void;
}

export function SegmentsEditor({ segments, onChange }: SegmentsEditorProps) {
  const { t } = useTranslation();
  const { errors, focusLater, announce } = useEditor();
  const format = useFormatters();
  const listError = errors.get('document.segments');
  return (
    <div className="flex min-w-0 flex-col gap-3">
      <ol className="m-0 flex min-w-0 list-none flex-col gap-4 p-0">
        {segments.map((segment, index) => {
          const base = `document.segments[${index}]`;
          const isSport = segment.type === 'sport';
          const label = isSport
            ? t('trainingPlan.library.segment.sportName', { number: index + 1, sport: t(`trainingPlan.library.sports.${segment.sport}`) })
            : t('trainingPlan.library.segment.transitionName', { number: index + 1 });
          const move = (delta: -1 | 1) => {
            onChange((list) => swap(list, index, index + delta));
            focusLater(segmentId(index + delta));
            announce(t('trainingPlan.library.segment.moved', { position: index + delta + 1, total: segments.length }));
          };
          return (
            <li key={index} className="min-w-0">
              <section
                id={segmentId(index)}
                tabIndex={-1}
                aria-label={label}
                className={cn(
                  'flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-background p-3 sm:p-4',
                  'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
                )}
              >
                <div className="flex min-w-0 flex-wrap items-center justify-between gap-2">
                  <h3 className="min-w-0 text-lg font-semibold">{label}</h3>
                  <div className="flex shrink-0 gap-1">
                    <Button variant="ghost" disabled={index === 0} aria-label={t('trainingPlan.library.segment.moveUp', { name: label })} title={t('trainingPlan.library.up')} onClick={() => move(-1)}>
                      <ArrowUp aria-hidden="true" className="size-4" />
                    </Button>
                    <Button variant="ghost" disabled={index === segments.length - 1} aria-label={t('trainingPlan.library.segment.moveDown', { name: label })} title={t('trainingPlan.library.down')} onClick={() => move(1)}>
                      <ArrowDown aria-hidden="true" className="size-4" />
                    </Button>
                    <Button
                      variant="ghost"
                      aria-label={t('trainingPlan.library.segment.remove', { name: label })}
                      title={t('trainingPlan.library.removeShort')}
                      onClick={() => {
                        onChange((list) => list.filter((_, i) => i !== index));
                        focusLater('segments-list');
                        announce(t('trainingPlan.library.segment.removed', { name: label }));
                      }}
                    >
                      <Trash2 aria-hidden="true" className="size-4" />
                    </Button>
                  </div>
                </div>
                {segment.type === 'sport' ? (
                  <>
                    <div className="max-w-xs">
                      <SelectField
                        label={t('trainingPlan.library.segment.sport')}
                        value={segment.sport}
                        error={errors.get(`${base}.sport`)}
                        onChange={(event) =>
                          onChange((list) => list.map((item, i) => (i === index && item.type === 'sport' ? { ...item, sport: event.target.value as SingleSport } : item)))
                        }
                      >
                        {SINGLE_SPORTS.map((sport) => (
                          <option key={sport} value={sport}>
                            {t(`trainingPlan.library.sports.${sport}`)}
                          </option>
                        ))}
                      </SelectField>
                    </div>
                    <NodeListEditor nodes={segment.nodes} parent={[]} segment={index} sport={segment.sport} />
                  </>
                ) : (
                  <div className="max-w-xs">
                    <NumberField
                      label={t('trainingPlan.library.segment.transitionSeconds')}
                      hint={format.duration(segment.durationSeconds) ?? undefined}
                      value={segment.durationSeconds}
                      error={errors.get(`${base}.durationSeconds`)}
                      onChange={(value) =>
                        onChange((list) => list.map((item, i) => (i === index && item.type === 'transition' ? { ...item, durationSeconds: value ?? 0 } : item)))
                      }
                    />
                  </div>
                )}
              </section>
            </li>
          );
        })}
      </ol>
      {listError ? (
        <p role="alert" className="text-sm text-danger">
          {listError}
        </p>
      ) : null}
      <div id="segments-list" tabIndex={-1} className="flex flex-wrap gap-2 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
        <Button
          variant="secondary"
          onClick={() => {
            onChange((list) => [...list, { type: 'sport', sport: 'run', nodes: [newStep()] }]);
            announce(t('trainingPlan.library.segment.added'));
          }}
        >
          <Plus aria-hidden="true" className="size-4" />
          {t('trainingPlan.library.segment.addSport')}
        </Button>
        <Button
          variant="secondary"
          onClick={() => {
            onChange((list) => [...list, { type: 'transition', durationSeconds: 120 }]);
            announce(t('trainingPlan.library.segment.added'));
          }}
        >
          <Timer aria-hidden="true" className="size-4" />
          {t('trainingPlan.library.segment.addTransition')}
        </Button>
      </div>
    </div>
  );
}
