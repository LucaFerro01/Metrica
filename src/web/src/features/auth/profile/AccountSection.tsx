import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, TextField } from '@/shared/ui';
import { updateDisplayName, type Account } from '../accountApi';
import { fieldMessage, type FieldError } from '../fieldMessage';
import { failureCode, type IdentityFailure } from '../problem';
import { DISPLAY_NAME_MAX } from '../rules';
import { ProfileSection } from './ProfileSection';
import { accountQueryKey } from './useAccount';

/** Nome visualizzato (modificabile) ed email (di sola lettura; assente per gli account nati da Strava). REQ-007. */
export function AccountSection({
  account,
  onUnauthenticated,
}: {
  account: Account;
  onUnauthenticated: (failure: IdentityFailure) => boolean;
}) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const submitting = useRef(false);
  const [name, setName] = useState(account.displayName);
  const [error, setError] = useState<FieldError>();
  const [outcome, setOutcome] = useState<'saved' | 'failed'>();
  const [pending, setPending] = useState(false);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const trimmed = name.trim();
    setOutcome(undefined);
    if (trimmed === '') {
      setError('displayNameRequired');
      return;
    }
    setError(undefined);
    submitting.current = true;
    setPending(true);
    const result = await updateDisplayName(trimmed);
    submitting.current = false;
    setPending(false);
    if (result.ok) {
      queryClient.setQueryData(accountQueryKey, result.data);
      setName(result.data.displayName);
      setOutcome('saved');
    } else if (!onUnauthenticated(result.failure)) {
      if (failureCode(result.failure) === 'invalid-display-name') setError('invalid-display-name');
      else setOutcome('failed');
    }
  }

  return (
    <ProfileSection title={t('auth.profile.account.title')}>
      <dl className="flex min-w-0 flex-col gap-1 text-sm">
        <dt className="font-medium">{t('auth.profile.account.email')}</dt>
        <dd className="min-w-0 break-words text-muted">{account.email ?? t('auth.profile.account.noEmail')}</dd>
      </dl>
      <form noValidate onSubmit={(event) => void onSubmit(event)} className="flex flex-col gap-4">
        <TextField
          label={t('auth.profile.account.displayName')}
          type="text"
          name="displayName"
          autoComplete="name"
          maxLength={DISPLAY_NAME_MAX}
          value={name}
          onChange={(event) => setName(event.target.value)}
          error={fieldMessage(t, error)}
        />
        {outcome === 'saved' ? (
          <p role="status" className="text-sm text-muted">
            {t('auth.profile.account.saved')}
          </p>
        ) : null}
        {outcome === 'failed' ? (
          <p role="alert" className="text-sm text-danger">
            {t('auth.profile.account.failed')}
          </p>
        ) : null}
        <Button type="submit" disabled={pending} className="self-start">
          {t('auth.profile.account.save')}
        </Button>
      </form>
    </ProfileSection>
  );
}
