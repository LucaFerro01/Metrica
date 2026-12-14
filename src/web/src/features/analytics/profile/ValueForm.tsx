import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, SelectField, TextField } from '@/shared/ui';
import { analyticsKeys, deleteProfileValue, putProfileValue } from '../data/analyticsApi';
import { todayIso } from '../data/dates';
import {
  birthDateMin,
  MAX_AGE_YEARS,
  NUMERIC_RULES,
  isNumericKind,
  isStaticKind,
  parseDecimal,
  SEX_VALUES,
  STATIC_VALID_FROM,
  VALID_FROM_MIN,
  validateValidFrom,
  validateValue,
  validFromMax,
  type ProfileKind,
} from '../data/profileRules';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { mapValueProblems, type ValidFromFieldError, type ValueFieldError } from './fieldErrors';

export interface ValueFormInitial {
  value: string;
  validFrom: string;
}

interface ValueFormProps {
  kind: ProfileKind;
  /** Testo già tradotto del tipo (titolo del gruppo). */
  kindLabel: string;
  /** Correzione di un valore esistente: testo e data precompilati. Assente = nuovo valore, data di oggi. */
  initial?: ValueFormInitial;
  /**
   * Solo per altezza, data di nascita e sesso: identificativi dei valori con una data diversa da `STATIC_VALID_FROM` (creati dalla
   * versione precedente). Dopo aver salvato il nuovo valore si cancellano; se la cancellazione fallisce si mostra l'errore generico e
   * si riprova al salvataggio successivo.
   */
  legacyIds?: readonly string[];
  /** Il valore è stato salvato (il modulo si chiude e l'esito si annuncia altrove). */
  onSaved: () => void;
  onCancel: () => void;
}

/**
 * Modulo per aggiungere o correggere un valore del profilo (REQ-007). Idempotente per tipo e data: salvare una data già presente la
 * corregge. Convalida come il servizio (intervalli di `profileRules`) e, se il servizio rifiuta, mostra i suoi codici per campo con
 * testi tradotti: mai testo del server né il valore inserito. Il focus va al primo campo, e al primo campo non valido dopo un errore.
 */
export function ValueForm({ kind, kindLabel, initial, legacyIds = [], onSaved, onCancel }: ValueFormProps) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const refresh = useRefreshAfterChange();
  const formRef = useRef<HTMLFormElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const selectRef = useRef<HTMLSelectElement>(null);
  const submitting = useRef(false);
  const paceId = useId();

  const [value, setValue] = useState(initial?.value ?? '');
  const [validFrom, setValidFrom] = useState(initial?.validFrom ?? todayIso());
  const [valueError, setValueError] = useState<ValueFieldError>();
  const [validFromError, setValidFromError] = useState<ValidFromFieldError>();
  const [formError, setFormError] = useState<'failed' | 'limit' | 'other'>();
  const [pending, setPending] = useState(false);
  const [focusInvalid, setFocusInvalid] = useState(0);

  useEffect(() => {
    (kind === 'sex' ? selectRef : inputRef).current?.focus();
  }, [kind]);

  // Dopo un tentativo non riuscito il focus va al primo campo non valido (nell'ordine del modulo).
  useEffect(() => {
    if (focusInvalid > 0) formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus();
  }, [focusInvalid]);

  const today = todayIso();
  const numeric = isNumericKind(kind);
  // Altezza, data di nascita e sesso valgono per tutte le attività: nessun campo data, `valid_from` fisso.
  const isStatic = isStaticKind(kind);
  const rule = numeric ? NUMERIC_RULES[kind] : undefined;

  function valueMessage(error: ValueFieldError | undefined): string | undefined {
    switch (error) {
      case undefined:
        return undefined;
      case 'required':
        return t('analytics.fieldErrors.value.required');
      case 'invalid':
        return kind === 'birth_date' ? t('analytics.fieldErrors.value.dateInvalid') : t('analytics.fieldErrors.value.invalid');
      case 'outOfRange':
        return rule
          ? t('analytics.fieldErrors.value.outOfRange', {
              min: format.number(rule.min, 2),
              max: format.number(rule.max, 2),
              unit: rule.unit,
            })
          : t('analytics.fieldErrors.value.dateOutOfRange', { years: MAX_AGE_YEARS });
      case 'unknownValue':
        return t('analytics.fieldErrors.value.unknownValue');
      case 'restNotBelowMax':
        return t('analytics.fieldErrors.value.restNotBelowMax');
      case 'unknown':
        return t('analytics.fieldErrors.unknown');
    }
  }

  function validFromMessage(error: ValidFromFieldError | undefined): string | undefined {
    switch (error) {
      case undefined:
        return undefined;
      case 'required':
        return t('analytics.fieldErrors.validFrom.required');
      case 'invalid':
        return t('analytics.fieldErrors.validFrom.invalid');
      case 'outOfRange':
        return t('analytics.fieldErrors.validFrom.outOfRange', {
          min: format.date(VALID_FROM_MIN),
          max: format.date(validFromMax(today)),
        });
      case 'unknown':
        return t('analytics.fieldErrors.unknown');
    }
  }

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const checkedValue = validateValue(kind, value, today);
    const checkedFrom = isStatic ? { ok: true as const, value: STATIC_VALID_FROM } : validateValidFrom(validFrom, today);
    setValueError(checkedValue.ok ? undefined : checkedValue.code);
    setValidFromError(checkedFrom.ok ? undefined : checkedFrom.code);
    setFormError(undefined);
    if (!checkedValue.ok || !checkedFrom.ok) {
      setFocusInvalid((tick) => tick + 1);
      return;
    }

    submitting.current = true;
    setPending(true);
    const result = await putProfileValue({ kind, validFrom: checkedFrom.value, value: checkedValue.value });
    submitting.current = false;
    setPending(false);

    if (result.ok) {
      // Zone, proposte e stato dipendono dalle soglie: si rileggono insieme al profilo.
      refresh(analyticsKeys.profile(), analyticsKeys.zones());
      if (legacyIds.length > 0) {
        submitting.current = true;
        setPending(true);
        const cleaned = await removeLegacy(legacyIds);
        submitting.current = false;
        setPending(false);
        if (!cleaned) {
          refresh(analyticsKeys.profile(), analyticsKeys.zones());
          setFormError('failed');
          return;
        }
        refresh(analyticsKeys.profile(), analyticsKeys.zones());
      }
      onSaved();
      return;
    }

    const { failure } = result;
    if (failure.kind === 'problem' && failure.status === 409 && failure.code === 'profile-value-limit') {
      setFormError('limit');
    } else if (failure.kind === 'problem' && failure.status === 400 && failure.fields.length > 0) {
      const mapped = mapValueProblems(failure.fields);
      setValueError(mapped.value);
      // Per i tipi senza data il campo non c'è: un errore su `validFrom` si mostra come errore generico del modulo.
      const from = isStatic ? undefined : mapped.validFrom;
      setValidFromError(from);
      setFormError((mapped.other || (isStatic && mapped.validFrom)) && !mapped.value && !from ? 'other' : undefined);
      if (mapped.value || from) setFocusInvalid((tick) => tick + 1);
    } else {
      setFormError('failed');
    }
  }

  // Ritmo di soglia e CSS: la conversione leggibile del numero scritto (solo se è nei limiti), come aiuto all'inserimento.
  let livePace: string | null = null;
  if (rule?.pace) {
    const number = parseDecimal(value);
    if (number !== null && number >= rule.min && number <= rule.max) livePace = format.paceText(number, rule.pace);
  }

  const valueLabel = numeric
    ? t('analytics.profile.form.value', { unit: rule?.unit ?? '' })
    : kind === 'sex'
      ? t('analytics.profile.form.valueSex')
      : t('analytics.profile.form.valueDate');

  return (
    <form ref={formRef} noValidate onSubmit={(event) => void onSubmit(event)} className="flex min-w-0 flex-col gap-3">
      <fieldset className="flex min-w-0 flex-col gap-3">
        <legend className="mb-2 text-sm font-semibold">{t('analytics.profile.form.legend', { kind: kindLabel })}</legend>

        {kind === 'sex' ? (
          <SelectField
            ref={selectRef}
            label={valueLabel}
            value={value}
            onChange={(event) => {
              setValue(event.target.value);
              setValueError(undefined);
            }}
            error={valueMessage(valueError)}
          >
            <option value="">{t('analytics.sex.choose')}</option>
            {SEX_VALUES.map((sex) => (
              <option key={sex} value={sex}>
                {t(`analytics.sex.${sex}`)}
              </option>
            ))}
          </SelectField>
        ) : (
          <div className="flex min-w-0 flex-col gap-1.5">
            <TextField
              ref={inputRef}
              label={valueLabel}
              type={kind === 'birth_date' ? 'date' : 'text'}
              inputMode={numeric ? 'decimal' : undefined}
              autoComplete="off"
              value={value}
              onChange={(event) => {
                setValue(event.target.value);
                setValueError(undefined);
              }}
              hint={
                rule
                  ? t('analytics.profile.rangeHint', {
                      min: format.number(rule.min, 2),
                      max: format.number(rule.max, 2),
                      unit: rule.unit,
                    })
                  : undefined
              }
              error={valueMessage(valueError)}
              describedByIds={livePace ? [paceId] : []}
              min={kind === 'birth_date' ? birthDateMin(today) : undefined}
              max={kind === 'birth_date' ? today : undefined}
            />
            {livePace ? (
              <p id={paceId} className="text-sm text-muted">
                {livePace}
              </p>
            ) : null}
          </div>
        )}

        {isStatic ? (
          <p className="text-sm text-muted">{t('analytics.profile.appliesToAll')}</p>
        ) : (
        <TextField
          label={t('analytics.profile.form.validFrom')}
          type="date"
          autoComplete="off"
          value={validFrom}
          onChange={(event) => {
            setValidFrom(event.target.value);
            setValidFromError(undefined);
          }}
          hint={t('analytics.profile.form.validFromHint')}
          error={validFromMessage(validFromError)}
          min={VALID_FROM_MIN}
          max={validFromMax(today)}
        />
        )}
        <div className="flex flex-wrap gap-2">
          <Button type="submit" disabled={pending}>
            {pending ? t('analytics.profile.form.saving') : t('analytics.profile.form.save')}
          </Button>
          <Button variant="secondary" onClick={onCancel} disabled={pending}>
            {t('analytics.profile.form.cancel')}
          </Button>
        </div>
      </fieldset>

      {formError ? (
        <p role="alert" className="text-sm text-danger">
          {formError === 'limit'
            ? t('analytics.profile.form.limitReached')
            : formError === 'other'
              ? t('analytics.fieldErrors.unknown')
              : t('analytics.profile.form.failed')}
        </p>
      ) : null}
    </form>
  );
}

/** Cancella i valori «vecchi» in sequenza; un 404 (già cancellato) conta come riuscito. `false` al primo errore. */
async function removeLegacy(ids: readonly string[]): Promise<boolean> {
  for (const id of ids) {
    const result = await deleteProfileValue(id);
    if (!result.ok && !(result.failure.kind === 'problem' && result.failure.code === 'profile-value-not-found')) return false;
  }
  return true;
}
