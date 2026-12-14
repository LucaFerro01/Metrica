import { useQuery } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, fetchProfile, type ProfileKindState, type ProfileResponse } from '../data/analyticsApi';
import { isStaticKind, PROFILE_KINDS } from '../data/profileRules';
import { LoadingStatus } from '../display/LoadingStatus';
import { Notice } from '../display/Notice';
import { RequestError } from '../display/RequestError';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { useNotice } from '../display/useNotice';
import { AnalysisSection } from '../page/AnalysisSection';
import { KindCard } from './KindCard';
import { ProposalsPanel } from './ProposalsPanel';
import { StaticKindCard } from './StaticKindCard';

/**
 * Sezione Profilo (REQ-006, REQ-007, REQ-008): proposte da confermare, valori correnti e storico per tipo, con aggiunta,
 * correzione e cancellazione. Carica, vuoto ed errore sono propri della sezione: un errore qui non toglie zone e costanti.
 */
export function ProfileSection() {
  const { t } = useTranslation();
  const query = useQuery({
    queryKey: analyticsKeys.profile(),
    queryFn: ({ signal }) => fetchProfile(signal),
    retry: false,
  });

  return (
    <AnalysisSection id="profile" title={t('analytics.sections.profile')} description={t('analytics.profile.description')}>
      {query.data ? (
        <ProfileBody profile={query.data} />
      ) : query.isError ? (
        <RequestError error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />
      ) : (
        <LoadingStatus label={t('analytics.profile.loading')} />
      )}
    </AnalysisSection>
  );
}

function ProfileBody({ profile }: { profile: ProfileResponse }) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const proposalNotice = useNotice();
  const byKind = new Map<string, ProfileKindState>(profile.kinds.map((state) => [state.kind, state]));
  const isEmpty = profile.kinds.every((state) => state.history.length === 0);

  return (
    <div className="flex min-w-0 flex-col gap-4">
      <details className="min-w-0 rounded-lg border border-border bg-surface px-4">
        <summary className="min-h-11 cursor-pointer py-2.5 text-sm font-medium focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
          {t('analytics.profile.retroactiveTitle')}
        </summary>
        <p className="pb-3 text-sm text-muted">{t('analytics.profile.retroactive')}</p>
      </details>

      {isEmpty ? <p>{t('analytics.profile.empty')}</p> : <p className="text-sm text-muted">{t('analytics.profile.asOf', { date: format.date(profile.asOf) })}</p>}

      <Notice controller={proposalNotice} />
      <ProposalsPanel proposals={profile.pendingProposals} notice={proposalNotice} />

      <div className="grid min-w-0 gap-4 md:grid-cols-2 2xl:grid-cols-3">
        {PROFILE_KINDS.map((kind) =>
          isStaticKind(kind) ? (
            <StaticKindCard key={kind} kind={kind} state={byKind.get(kind)} />
          ) : (
            <KindCard key={kind} kind={kind} state={byKind.get(kind)} />
          ),
        )}
      </div>
    </div>
  );
}

