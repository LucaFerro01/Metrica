import { useQuery } from '@tanstack/react-query';
import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, TextField } from '@/shared/ui';
import { analyticsKeys, fetchLoadSettings, putLoadSettings, type LoadSettings } from '../data/analyticsApi';
import type { FieldProblem } from '../data/problems';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import { LoadingStatus } from '../display/LoadingStatus';
import { Notice } from '../display/Notice';
import { RequestError } from '../display/RequestError';
import { useNotice } from '../display/useNotice';
import { AnalysisSection } from '../page/AnalysisSection';
import { useEffect, useRef } from 'react';

/** Costanti di carico ammesse (giorni): interi da 1 a 365, come nel servizio. */
export const LOAD_DAYS_MIN = 1;
export const LOAD_DAYS_MAX = 365;

type DaysError = 'required' | 'invalid' | 'outOfRange' | 'unknown';

/** Valida i giorni scritti: intero (anche con segno) da 1 a 365. */
function validateDays(raw: string): { ok: true; value: number } | { ok: false; error: DaysError } {
  const text = raw.trim();
  if (text === '') return { ok: false, error: 'required' };
  if (!/^[+-]?\d+$/.test(text)) return { ok: false, error: 'invalid' };
  const value = Number(text);
  return value < LOAD_DAYS_MIN || value > LOAD_DAYS_MAX ? { ok: false, error: 'outOfRange' } : { ok: true, value };
}

function daysErrorOf(fields: readonly FieldProblem[], field: 'ctlDays' | 'atlDays'): DaysError | undefined {
  const code = fields.find((item) => item.field === field)?.code;
  if (code === undefined && !fields.some((item) => item.field === field)) return undefined;
  switch (code) {
    case 'required':
      return 'required';
    case 'invalid-type':
    case 'invalid-format':
    case 'not-finite':
      return 'invalid';
    case 'out-of-range':
      return 'outOfRange';
    default:
      return 'unknown';
  }
}

/**
 * Sezione Costanti di carico (REQ-015, REQ-027): i giorni su cui si calcolano CTL (forma) e ATL (fatica), da 1 a 365. Salvarle non
 * avvia nessun ricalcolo: la curva si calcola alla lettura.
 */
export function LoadSettingsSection() {
  const { t } = useTranslation();
  const notice = useNotice();
  const query = useQuery({
    queryKey: analyticsKeys.loadSettings(),
    queryFn: ({ signal }) => fetchLoadSettings(signal),
    retry: false,
  });

  return (
    <AnalysisSection id="load" title={t('analytics.sections.load')} description={t('analytics.load.description')}>
      <Notice controller={notice} />
      {query.data ? (
        // La chiave riparte dai valori salvati: dopo un salvataggio il modulo mostra quelli del servizio.
        <LoadForm key={`${query.data.ctlDays}-${query.data.atlDays}`} saved={query.data} notice={notice} />
      ) : query.isError ? (
        <RequestError error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />
      ) : (
        <LoadingStatus label={t('analytics.load.loading')} />
      )}
    </AnalysisSection>
  );
}

function LoadForm({ saved, notice }: { saved: LoadSettings; notice: ReturnType<typeof useNotice> }) {
  const { t } = useTranslation();
  const refresh = useRefreshAfterChange();
  const formRef = useRef<HTMLFormElement>(null);
  const submitting = useRef(false);
  const [ctl, setCtl] = useState(String(saved.ctlDays));
  const [atl, setAtl] = useState(String(saved.atlDays));
  const [ctlError, setCtlError] = useState<DaysError>();
  const [atlError, setAtlError] = useState<DaysError>();
  const [pending, setPending] = useState(false);
  const [focusInvalid, setFocusInvalid] = useState(0);

  useEffect(() => {
    if (focusInvalid > 0) formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus();
  }, [focusInvalid]);

  function message(error: DaysError | undefined): string | undefined {
    switch (error) {
      case undefined:
        return undefined;
      case 'required':
        return t('analytics.fieldErrors.days.required');
      case 'invalid':
        return t('analytics.fieldErrors.days.invalid');
      case 'outOfRange':
        return t('analytics.fieldErrors.days.outOfRange', { min: LOAD_DAYS_MIN, max: LOAD_DAYS_MAX });
      case 'unknown':
        return t('analytics.fieldErrors.unknown');
    }
  }

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const checkedCtl = validateDays(ctl);
    const checkedAtl = validateDays(atl);
    setCtlError(checkedCtl.ok ? undefined : checkedCtl.error);
    setAtlError(checkedAtl.ok ? undefined : checkedAtl.error);
    notice.clear();
    if (!checkedCtl.ok || !checkedAtl.ok) {
      setFocusInvalid((tick) => tick + 1);
      return;
    }

    submitting.current = true;
    setPending(true);
    const result = await putLoadSettings({ ctlDays: checkedCtl.value, atlDays: checkedAtl.value });
    submitting.current = false;
    setPending(false);

    if (result.ok) {
      // Nessun ricalcolo: si rilegge solo il valore salvato (e lo stato, per coerenza con le altre modifiche).
      refresh(analyticsKeys.loadSettings());
      notice.show('success', t('analytics.load.saved'));
      return;
    }
    const fields = result.failure.kind === 'problem' && result.failure.status === 400 ? result.failure.fields : [];
    const ctlProblem = daysErrorOf(fields, 'ctlDays');
    const atlProblem = daysErrorOf(fields, 'atlDays');
    if (ctlProblem || atlProblem) {
      setCtlError(ctlProblem);
      setAtlError(atlProblem);
      setFocusInvalid((tick) => tick + 1);
    } else {
      notice.show('error', t('analytics.load.failed'));
    }
  }

  const hint = t('analytics.load.hint', { min: LOAD_DAYS_MIN, max: LOAD_DAYS_MAX });
  return (
    <form ref={formRef} noValidate onSubmit={(event) => void onSubmit(event)} className="flex max-w-md min-w-0 flex-col gap-4">
      <TextField
        label={t('analytics.load.ctlDays')}
        inputMode="numeric"
        autoComplete="off"
        value={ctl}
        onChange={(event) => {
          setCtl(event.target.value);
          setCtlError(undefined);
        }}
        hint={hint}
        error={message(ctlError)}
      />
      <TextField
        label={t('analytics.load.atlDays')}
        inputMode="numeric"
        autoComplete="off"
        value={atl}
        onChange={(event) => {
          setAtl(event.target.value);
          setAtlError(undefined);
        }}
        hint={hint}
        error={message(atlError)}
      />
      <Button type="submit" disabled={pending} className="self-start">
        {pending ? t('analytics.load.saving') : t('analytics.load.save')}
      </Button>
    </form>
  );
}
