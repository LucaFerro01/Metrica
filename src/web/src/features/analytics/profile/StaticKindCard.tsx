import { useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { analyticsKeys, deleteProfileValue, type ProfileKindState, type ProfileValueEntry } from '../data/analyticsApi';
import { isNumericKind, STATIC_VALID_FROM, type StaticKind } from '../data/profileRules';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import { ConfirmBar } from '../display/ConfirmBar';
import { Notice } from '../display/Notice';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { useNotice } from '../display/useNotice';
import { ValueForm } from './ValueForm';

interface StaticKindCardProps {
  kind: StaticKind;
  state: ProfileKindState | undefined;
}

/**
 * Scheda di altezza, data di nascita e sesso: un solo valore che vale per tutte le attività, senza data di validità né storico.
 * Si salva sempre con `STATIC_VALID_FROM`. Se la versione precedente ha lasciato valori con altre date, si mostra il più recente e
 * al salvataggio gli altri si cancellano; «Rimuovi» cancella tutti i valori del tipo.
 */
export function StaticKindCard({ kind, state }: StaticKindCardProps) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const refresh = useRefreshAfterChange();
  const headingId = useId();
  const notice = useNotice();
  const editRef = useRef<HTMLButtonElement>(null);
  const removeRef = useRef<HTMLButtonElement>(null);

  const [formKey, setFormKey] = useState<number | null>(null);
  const [confirming, setConfirming] = useState(false);
  const [removing, setRemoving] = useState(false);

  const label = t(`analytics.kinds.${kind}`);
  // Il valore da mostrare è il più recente per data; gli altri (dati legacy) sono da ripulire al prossimo salvataggio.
  const entries = [...(state?.history ?? [])].sort((a, b) => b.validFrom.localeCompare(a.validFrom));
  const current: ProfileValueEntry | undefined = entries[0];
  const legacyIds = entries.filter((entry) => entry.validFrom !== STATIC_VALID_FROM).map((entry) => entry.id);
  const described = current ? format.describeValue(kind, current) : null;
  const initialValue = current
    ? isNumericKind(kind)
      ? current.valueNumber === null
        ? ''
        : String(current.valueNumber)
      : (current.valueText ?? '')
    : '';

  async function remove() {
    setRemoving(true);
    let failed = false;
    for (const entry of entries) {
      const result = await deleteProfileValue(entry.id);
      if (!result.ok && !(result.failure.kind === 'problem' && result.failure.code === 'profile-value-not-found')) {
        failed = true;
        break;
      }
    }
    setRemoving(false);
    setConfirming(false);
    refresh(analyticsKeys.profile(), analyticsKeys.zones());
    notice.show(failed ? 'error' : 'success', failed ? t('analytics.profile.notices.removeFailed') : t('analytics.profile.notices.removed'));
  }

  return (
    <article aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 rounded-xl border border-border bg-surface p-4">
      <h3 id={headingId} className="text-base font-semibold">
        {label}
      </h3>

      {described ? (
        <div className="min-w-0">
          <p className="text-2xl font-semibold tracking-tight break-words">{described.main}</p>
          {described.pace ? <p className="text-sm text-muted">{described.pace}</p> : null}
          <p className="text-sm text-muted">{t('analytics.profile.appliesToAll')}</p>
        </div>
      ) : (
        <p className="text-muted">{t('analytics.profile.notSet')}</p>
      )}

      <Notice controller={notice} />

      {formKey !== null ? (
        <ValueForm
          key={formKey}
          kind={kind}
          kindLabel={label}
          initial={current ? { value: initialValue, validFrom: STATIC_VALID_FROM } : undefined}
          legacyIds={legacyIds}
          onSaved={() => {
            setFormKey(null);
            notice.show('success', t('analytics.profile.notices.saved'));
          }}
          onCancel={() => {
            setFormKey(null);
            editRef.current?.focus();
          }}
        />
      ) : null}

      <div className="flex flex-wrap gap-2">
        <Button
          ref={editRef}
          variant="secondary"
          aria-label={t(current ? 'analytics.profile.form.editStaticLabel' : 'analytics.profile.form.addLabel', { kind: label })}
          onClick={() => {
            notice.clear();
            setConfirming(false);
            setFormKey((key) => (key ?? 0) + 1);
          }}
        >
          {t(current ? 'analytics.profile.history.edit' : 'analytics.profile.form.add')}
        </Button>
        {current ? (
          <Button
            ref={removeRef}
            variant="ghost"
            aria-label={t('analytics.profile.form.removeStaticLabel', { kind: label })}
            aria-expanded={confirming}
            onClick={() => {
              notice.clear();
              setConfirming(true);
            }}
          >
            {t('analytics.profile.history.remove')}
          </Button>
        ) : null}
      </div>

      {confirming ? (
        <ConfirmBar
          text={t('analytics.profile.form.confirmRemoveStatic', { kind: label })}
          confirmLabel={t('analytics.profile.history.confirmRemoveYes')}
          cancelLabel={t('analytics.profile.history.cancel')}
          busy={removing}
          onConfirm={() => void remove()}
          onCancel={() => {
            setConfirming(false);
            removeRef.current?.focus();
          }}
        />
      ) : null}
    </article>
  );
}
