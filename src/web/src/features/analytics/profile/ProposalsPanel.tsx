import { useId, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import {
  analyticsKeys,
  confirmProposal,
  rejectProposal,
  type Failure,
  type ProposalEntry,
} from '../data/analyticsApi';
import { NUMERIC_RULES } from '../data/profileRules';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import type { NoticeController } from '../display/useNotice';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { confidenceLevel, explanationLines } from './explanation';

/** Le soglie che il servizio sa proporre. */
function isProposalKind(kind: string): kind is 'ftp' | 'hr_max' {
  return kind === 'ftp' || kind === 'hr_max';
}

interface ProposalsPanelProps {
  proposals: readonly ProposalEntry[];
  /** Messaggio di esito condiviso dalla sezione (il pannello sparisce quando l'ultima proposta è decisa). */
  notice: NoticeController;
}

/**
 * Soglie proposte dal servizio (REQ-008, AC-008): ognuna con valore, confidenza, spiegazione dai codici e avvertenza di
 * indicatività. Diventano soglie solo con «Conferma» (valore da oggi); «Rifiuta» non le ripropone per gli stessi dati.
 */
export function ProposalsPanel({ proposals, notice }: ProposalsPanelProps) {
  const { t } = useTranslation();
  const titleId = useId();
  const [busy, setBusy] = useState(false);
  const refresh = useRefreshAfterChange();

  const items = proposals.filter((proposal) => isProposalKind(proposal.kind));
  if (items.length === 0) return null;

  function fail(failure: Failure, action: 'confirm' | 'reject') {
    const code = failure.kind === 'problem' ? failure.code : undefined;
    if (code === 'proposal-not-pending') {
      refresh(analyticsKeys.profile());
      notice.show('error', t('analytics.proposals.notices.notPending'));
    } else if (code === 'proposal-not-found') {
      refresh(analyticsKeys.profile());
      notice.show('error', t('analytics.proposals.notices.notFound'));
    } else if (action === 'confirm' && code === 'proposal-value-invalid') {
      notice.show('error', t('analytics.proposals.notices.valueInvalid'));
    } else if (action === 'confirm' && code === 'profile-value-limit') {
      notice.show('error', t('analytics.proposals.notices.limitReached'));
    } else {
      notice.show('error', t('analytics.proposals.notices.failed'));
    }
  }

  async function decide(proposal: ProposalEntry, action: 'confirm' | 'reject') {
    setBusy(true);
    notice.clear();
    const result = action === 'confirm' ? await confirmProposal(proposal.id) : await rejectProposal(proposal.id);
    setBusy(false);
    if (!result.ok) {
      fail(result.failure, action);
      return;
    }
    // Confermare crea un valore del profilo (e un ricalcolo): zone e stato cambiano insieme al profilo.
    refresh(analyticsKeys.profile(), analyticsKeys.zones());
    notice.show('success', action === 'confirm' ? t('analytics.proposals.notices.confirmed') : t('analytics.proposals.notices.rejected'));
  }

  return (
    <section aria-labelledby={titleId} className="mb-6 flex min-w-0 flex-col gap-3">
      <div>
        <h3 id={titleId} className="text-lg font-semibold">
          {t('analytics.proposals.title')}
        </h3>
        <p className="mt-1 text-muted">{t('analytics.proposals.description')}</p>
      </div>
      <div className="grid min-w-0 gap-4 md:grid-cols-2">
        {items.map((proposal) => (
          <ProposalCard key={proposal.id} proposal={proposal} busy={busy} onDecide={(action) => void decide(proposal, action)} />
        ))}
      </div>
    </section>
  );
}

interface ProposalCardProps {
  proposal: ProposalEntry;
  busy: boolean;
  onDecide: (action: 'confirm' | 'reject') => void;
}

function ProposalCard({ proposal, busy, onDecide }: ProposalCardProps) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const headingId = useId();
  const kind = proposal.kind as 'ftp' | 'hr_max';
  const label = t(`analytics.kinds.${kind}`);
  const title = t('analytics.proposals.proposed', { kind: label, value: format.withUnit(proposal.value, NUMERIC_RULES[kind].unit) });
  const level = confidenceLevel(proposal.confidence);
  const lines = explanationLines(proposal.explanation, t, format);

  return (
    <article aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 rounded-xl border border-border bg-surface p-4">
      <h4 id={headingId} className="text-base font-semibold break-words">
        {title}
      </h4>
      {level ? <p className="text-sm">{t('analytics.proposals.confidence', { level: t(`analytics.proposals.levels.${level}`) })}</p> : null}
      <p className="text-sm text-muted">{t('analytics.proposals.disclaimer')}</p>
      <details className="min-w-0 text-sm">
        <summary className="min-h-11 cursor-pointer py-2 font-medium focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
          {t('analytics.proposals.how')}
        </summary>
        <ul className="mt-1 flex list-disc flex-col gap-1 pl-5 text-muted">
          {lines.map((line) => (
            <li key={line} className="break-words">
              {line}
            </li>
          ))}
        </ul>
      </details>
      <div className="flex flex-wrap gap-2">
        <Button aria-label={t('analytics.proposals.confirmLabel', { kind: label })} disabled={busy} onClick={() => onDecide('confirm')}>
          {t('analytics.proposals.confirm')}
        </Button>
        <Button
          variant="secondary"
          aria-label={t('analytics.proposals.rejectLabel', { kind: label })}
          disabled={busy}
          onClick={() => onDecide('reject')}
        >
          {t('analytics.proposals.reject')}
        </Button>
      </div>
    </article>
  );
}
