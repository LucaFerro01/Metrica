import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, TextField } from '@/shared/ui';
import { analyticsKeys, putZoneLimits, type ZoneBandEntry } from '../data/analyticsApi';
import type { FieldProblem } from '../data/problems';
import { formatPace } from '../data/units';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { limitToInput, validateLimits, ZONE_RULES, type LimitErrorCode, type ZoneMetric } from '../data/zoneRules';

type GroupError = 'notMonotonic' | 'invalidCount' | 'required' | 'invalid' | 'outOfRange' | 'unknown';

/** Errore dell'insieme dei limiti dai codici del servizio (un solo errore, sul campo `limits`). */
function groupErrorOf(fields: readonly FieldProblem[]): GroupError {
  switch (fields.find((field) => field.field === 'limits')?.code) {
    case 'not-monotonic':
      return 'notMonotonic';
    case 'out-of-range':
      return 'outOfRange';
    case 'invalid-count':
      return 'invalidCount';
    case 'required':
      return 'required';
    case 'invalid-type':
    case 'invalid-format':
    case 'not-finite':
      return 'invalid';
    default:
      return 'unknown';
  }
}

interface ZoneLimitsFormProps {
  metric: ZoneMetric;
  metricLabel: string;
  /** Zone attuali: da qui si precompilano i limiti. `null` se mancano (campi vuoti). */
  bands: readonly ZoneBandEntry[] | null;
  onSaved: () => void;
  onCancel: () => void;
}

/**
 * Modulo dei limiti delle zone di una metrica (REQ-010): un campo per limite (uno in meno del numero di zone), con le stesse regole
 * del servizio. Il ritmo si scrive `m:ss` e si invia in secondi per distanza. Gli errori si mostrano con testi dai codici, per campo
 * (formato, intervallo) e per insieme (ordine, numero), collegati ai campi con `aria-describedby`.
 */
export function ZoneLimitsForm({ metric, metricLabel, bands, onSaved, onCancel }: ZoneLimitsFormProps) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const refresh = useRefreshAfterChange();
  const rule = ZONE_RULES[metric];
  const hintId = useId();
  const groupErrorId = useId();
  const formRef = useRef<HTMLFormElement>(null);
  const firstRef = useRef<HTMLInputElement>(null);
  const submitting = useRef(false);

  const [values, setValues] = useState<string[]>(() =>
    Array.from({ length: rule.limits }, (_, index) => {
      const bound = bands?.[index]?.upperBound;
      return typeof bound === 'number' ? limitToInput(metric, bound) : '';
    }),
  );
  const [fieldErrors, setFieldErrors] = useState<(LimitErrorCode | null)[]>([]);
  const [groupError, setGroupError] = useState<GroupError>();
  const [failed, setFailed] = useState(false);
  const [pending, setPending] = useState(false);
  const [focusInvalid, setFocusInvalid] = useState(0);

  useEffect(() => {
    firstRef.current?.focus();
  }, []);

  useEffect(() => {
    if (focusInvalid > 0) formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus();
  }, [focusInvalid]);

  const rangeParams = {
    min: rule.pace ? (formatPace(rule.min) ?? '') : format.number(rule.min, 2),
    max: rule.pace ? (formatPace(rule.max) ?? '') : format.number(rule.max, 2),
    unit: rule.unit,
  };

  function fieldMessage(error: LimitErrorCode | null | undefined): string | undefined {
    switch (error) {
      case 'required':
        return t('analytics.fieldErrors.limits.required');
      case 'invalid':
        return t('analytics.fieldErrors.limits.invalid');
      case 'outOfRange':
        return t('analytics.fieldErrors.limits.outOfRange', rangeParams);
      default:
        return undefined;
    }
  }

  function groupMessage(error: GroupError | undefined): string | undefined {
    switch (error) {
      case undefined:
        return undefined;
      case 'notMonotonic':
        return rule.pace ? t('analytics.fieldErrors.limits.notMonotonicDescending') : t('analytics.fieldErrors.limits.notMonotonicAscending');
      case 'invalidCount':
        return t('analytics.fieldErrors.limits.invalidCount');
      case 'required':
        return t('analytics.fieldErrors.limits.required');
      case 'invalid':
        return t('analytics.fieldErrors.limits.invalid');
      case 'outOfRange':
        return t('analytics.fieldErrors.limits.outOfRange', rangeParams);
      case 'unknown':
        return t('analytics.fieldErrors.unknown');
    }
  }

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const checked = validateLimits(metric, values);
    setFieldErrors(checked.fieldErrors);
    setGroupError(checked.groupError ?? undefined);
    setFailed(false);
    if (!checked.limits) {
      setFocusInvalid((tick) => tick + 1);
      return;
    }

    submitting.current = true;
    setPending(true);
    const result = await putZoneLimits(metric, checked.limits);
    submitting.current = false;
    setPending(false);

    if (result.ok) {
      // Le zone cambiano e parte il ricalcolo del tempo nelle zone: si rilegge anche lo stato.
      refresh(analyticsKeys.zones());
      onSaved();
    } else if (result.failure.kind === 'problem' && result.failure.status === 400 && result.failure.fields.length > 0) {
      setGroupError(groupErrorOf(result.failure.fields));
      setFocusInvalid((tick) => tick + 1);
    } else {
      setFailed(true);
    }
  }

  const groupMessageText = groupMessage(groupError);

  return (
    <form ref={formRef} noValidate onSubmit={(event) => void onSubmit(event)} className="flex min-w-0 flex-col gap-3">
      <fieldset aria-describedby={hintId} className="flex min-w-0 flex-col gap-3">
        <legend className="mb-2 text-sm font-semibold">{t('analytics.zones.legend', { metric: metricLabel })}</legend>
        <p id={hintId} className="text-sm text-muted">
          {rule.pace ? t('analytics.zones.hintDescending', rangeParams) : t('analytics.zones.hintAscending', rangeParams)}
        </p>
        {values.map((value, index) => (
          <TextField
            key={index}
            ref={index === 0 ? firstRef : undefined}
            label={t('analytics.zones.limitLabel', { from: index + 1, to: index + 2, unit: rule.unit })}
            inputMode={rule.pace ? 'text' : 'decimal'}
            autoComplete="off"
            value={value}
            onChange={(event) => {
              const next = [...values];
              next[index] = event.target.value;
              setValues(next);
              setFieldErrors((errors) => errors.map((error, at) => (at === index ? null : error)));
              setGroupError(undefined);
            }}
            error={fieldMessage(fieldErrors[index])}
            invalid={groupError !== undefined}
            describedByIds={groupMessageText ? [groupErrorId] : []}
          />
        ))}
        {groupMessageText ? (
          <p id={groupErrorId} role="alert" className="text-sm text-danger">
            {groupMessageText}
          </p>
        ) : null}
        <div className="flex flex-wrap gap-2">
          <Button type="submit" disabled={pending}>
            {pending ? t('analytics.zones.saving') : t('analytics.zones.save')}
          </Button>
          <Button variant="secondary" onClick={onCancel} disabled={pending}>
            {t('analytics.zones.cancel')}
          </Button>
        </div>
      </fieldset>

      <p className="text-sm text-muted">{t('analytics.zones.recomputeNote')}</p>

      {failed ? (
        <p role="alert" className="text-sm text-danger">
          {t('analytics.zones.notices.failed')}
        </p>
      ) : null}
    </form>
  );
}
