import { useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { analyticsKeys, deleteProfileValue, type ProfileKindState, type ProfileValueEntry } from '../data/analyticsApi';
import { isNumericKind, type ProfileKind } from '../data/profileRules';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import { ConfirmBar } from '../display/ConfirmBar';
import { Notice } from '../display/Notice';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { useNotice } from '../display/useNotice';
import { ValueForm, type ValueFormInitial } from './ValueForm';

/** Valori dello storico mostrati prima di «Mostra tutto» (i più recenti). */
const HISTORY_PREVIEW = 5;

interface KindCardProps {
  kind: ProfileKind;
  /** Stato del tipo dal servizio; `undefined` se la risposta non lo contiene (si mostra «non impostato»). */
  state: ProfileKindState | undefined;
}

/** Il testo di un valore come lo si scrive nel modulo (numeri senza unità, data o sesso così come sono). */
function formInitial(kind: ProfileKind, entry: ProfileValueEntry): ValueFormInitial {
  const value = isNumericKind(kind) ? (entry.valueNumber === null ? '' : String(entry.valueNumber)) : (entry.valueText ?? '');
  return { value, validFrom: entry.validFrom };
}

/**
 * Scheda di un tipo del profilo (REQ-006, REQ-007): valore in vigore con la data da cui vale, storico (dal più recente), modulo per
 * aggiungere o correggere e cancellazione con conferma. Dopo ogni azione il focus va al messaggio di esito.
 */
export function KindCard({ kind, state }: KindCardProps) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const refresh = useRefreshAfterChange();
  const headingId = useId();
  const notice = useNotice();
  const addRef = useRef<HTMLButtonElement>(null);
  const removeRefs = useRef(new Map<string, HTMLButtonElement>());

  const [form, setForm] = useState<{ initial?: ValueFormInitial; key: number } | null>(null);
  const [confirmingId, setConfirmingId] = useState<string | null>(null);
  const [removing, setRemoving] = useState(false);
  const [showAll, setShowAll] = useState(false);

  const label = t(`analytics.kinds.${kind}`);
  // Dal più recente al più vecchio; il servizio li dà dal più vecchio.
  const history = [...(state?.history ?? [])].sort((a, b) => b.validFrom.localeCompare(a.validFrom));
  const shown = showAll ? history : history.slice(0, HISTORY_PREVIEW);
  const inForce = state?.inForce ?? null;
  const current = inForce ? format.describeValue(kind, inForce) : null;

  async function remove(entry: ProfileValueEntry) {
    setRemoving(true);
    const result = await deleteProfileValue(entry.id);
    setRemoving(false);
    setConfirmingId(null);
    if (result.ok) {
      refresh(analyticsKeys.profile(), analyticsKeys.zones());
      notice.show('success', t('analytics.profile.notices.removed'));
      return;
    }
    const code = result.failure.kind === 'problem' ? result.failure.code : undefined;
    if (code === 'hr-rest-not-below-hr-max') {
      notice.show('error', t('analytics.profile.notices.removeRestNotBelowMax'));
    } else if (code === 'profile-value-not-found') {
      refresh(analyticsKeys.profile());
      notice.show('error', t('analytics.profile.notices.removeNotFound'));
    } else {
      notice.show('error', t('analytics.profile.notices.removeFailed'));
    }
  }

  return (
    <article aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 rounded-xl border border-border bg-surface p-4">
      <h3 id={headingId} className="text-base font-semibold">
        {label}
      </h3>

      {inForce && current ? (
        <div className="min-w-0">
          <p className="text-2xl font-semibold tracking-tight break-words">{current.main}</p>
          {current.pace ? <p className="text-sm text-muted">{current.pace}</p> : null}
          <p className="text-sm text-muted">{t('analytics.profile.inForceSince', { date: format.date(inForce.validFrom) })}</p>
        </div>
      ) : (
        <p className="text-muted">{t('analytics.profile.notSet')}</p>
      )}

      <Notice controller={notice} />

      {form ? (
        <ValueForm
          key={form.key}
          kind={kind}
          kindLabel={label}
          initial={form.initial}
          onSaved={() => {
            setForm(null);
            notice.show('success', t('analytics.profile.notices.saved'));
          }}
          onCancel={() => {
            setForm(null);
            addRef.current?.focus();
          }}
        />
      ) : null}

      <Button
        ref={addRef}
        variant="secondary"
        className="self-start"
        aria-label={t('analytics.profile.form.addLabel', { kind: label })}
        onClick={() => {
          notice.clear();
          setForm((current) => ({ key: (current?.key ?? 0) + 1 }));
        }}
      >
        {t('analytics.profile.form.add')}
      </Button>

      {history.length > 0 ? (
        <ul aria-label={t('analytics.profile.history.label', { kind: label })} className="flex min-w-0 flex-col divide-y divide-border">
          {shown.map((entry) => {
            const described = format.describeValue(kind, entry);
            const date = format.date(entry.validFrom);
            const isInForce = entry.id === inForce?.id;
            return (
              <li key={entry.id} className="flex min-w-0 flex-col gap-2 py-2">
                <div className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
                  <span className="min-w-0 break-words">
                    {`${date}: ${described.main}${described.pace ? ` (${described.pace})` : ''}`}
                  </span>
                  {isInForce ? (
                    <span className="rounded-full border border-border px-2 py-0.5 text-xs text-muted">{t('analytics.profile.history.inForce')}</span>
                  ) : null}
                </div>
                <div className="flex flex-wrap gap-2">
                  <Button
                    variant="ghost"
                    aria-label={t('analytics.profile.history.editLabel', { date })}
                    onClick={() => {
                      notice.clear();
                      setConfirmingId(null);
                      setForm((current) => ({ initial: formInitial(kind, entry), key: (current?.key ?? 0) + 1 }));
                    }}
                  >
                    {t('analytics.profile.history.edit')}
                  </Button>
                  <Button
                    variant="ghost"
                    aria-label={t('analytics.profile.history.removeLabel', { date })}
                    aria-expanded={confirmingId === entry.id}
                    ref={(element) => {
                      if (element) removeRefs.current.set(entry.id, element);
                      else removeRefs.current.delete(entry.id);
                    }}
                    onClick={() => {
                      notice.clear();
                      setConfirmingId(entry.id);
                    }}
                  >
                    {t('analytics.profile.history.remove')}
                  </Button>
                </div>
                {confirmingId === entry.id ? (
                  <ConfirmBar
                    text={t('analytics.profile.history.confirmRemove', { date })}
                    confirmLabel={t('analytics.profile.history.confirmRemoveYes')}
                    cancelLabel={t('analytics.profile.history.cancel')}
                    busy={removing}
                    onConfirm={() => void remove(entry)}
                    onCancel={() => {
                      setConfirmingId(null);
                      removeRefs.current.get(entry.id)?.focus();
                    }}
                  />
                ) : null}
              </li>
            );
          })}
        </ul>
      ) : null}

      {history.length > HISTORY_PREVIEW ? (
        <Button variant="ghost" className="self-start" onClick={() => setShowAll((all) => !all)}>
          {showAll ? t('analytics.profile.history.showLess') : t('analytics.profile.history.showAll', { count: history.length })}
        </Button>
      ) : null}
    </article>
  );
}
