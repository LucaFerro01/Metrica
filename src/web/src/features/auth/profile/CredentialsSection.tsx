import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, TextField } from '@/shared/ui';
import { addCredentials } from '../accountApi';
import { fieldMessage, type FieldError } from '../fieldMessage';
import { failureCode, type IdentityFailure } from '../problem';
import { PASSWORD_MAX, PASSWORD_MIN } from '../rules';
import { ProfileSection } from './ProfileSection';
import { accountQueryKey } from './useAccount';

/** «Aggiungi email e password» per un account nato da Strava (REQ-008). Stesse regole della registrazione. */
export function CredentialsSection({
  onUnauthenticated,
}: {
  onUnauthenticated: (failure: IdentityFailure) => boolean;
}) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const submitting = useRef(false);
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [errors, setErrors] = useState<{ email?: FieldError; password?: FieldError }>({});
  const [formError, setFormError] = useState<'rate-limited' | 'generic'>();
  const [pending, setPending] = useState(false);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const trimmed = email.trim();
    const local: { email?: FieldError; password?: FieldError } = {};
    if (trimmed === '') local.email = 'emailRequired';
    if (password.length < PASSWORD_MIN || password.length > PASSWORD_MAX) local.password = 'weak-password';
    setErrors(local);
    setFormError(undefined);
    if (local.email || local.password) return;

    submitting.current = true;
    setPending(true);
    const result = await addCredentials(trimmed, password);
    submitting.current = false;
    setPending(false);
    if (result.ok) {
      setPassword('');
      // L'account ora ha la password: la sezione lascia il posto al cambio password.
      queryClient.setQueryData(accountQueryKey, result.data);
      return;
    }
    if (onUnauthenticated(result.failure)) return;
    const code = failureCode(result.failure);
    if (code === 'email-in-use' || code === 'invalid-email') {
      setErrors({ email: code });
    } else if (code === 'weak-password') {
      setErrors({ password: 'weak-password' });
      setPassword('');
    } else if (code === 'already-has-password') {
      await queryClient.invalidateQueries({ queryKey: accountQueryKey });
    } else {
      setFormError(code === 'rate-limited' ? 'rate-limited' : 'generic');
    }
  }

  return (
    <ProfileSection title={t('auth.profile.credentials.title')}>
      <p className="text-sm text-muted">{t('auth.profile.credentials.description')}</p>
      <form noValidate onSubmit={(event) => void onSubmit(event)} className="flex flex-col gap-4">
        {formError ? (
          <p role="alert" className="text-sm text-danger">
            {formError === 'rate-limited' ? t('auth.profile.rateLimited') : t('auth.profile.credentials.failed')}
          </p>
        ) : null}
        <TextField
          label={t('auth.fields.email')}
          type="email"
          name="email"
          autoComplete="email"
          inputMode="email"
          autoCapitalize="none"
          spellCheck={false}
          value={email}
          onChange={(event) => setEmail(event.target.value)}
          error={fieldMessage(t, errors.email)}
        />
        <TextField
          label={t('auth.fields.password')}
          type="password"
          name="password"
          autoComplete="new-password"
          hint={t('auth.fields.passwordHint', { min: PASSWORD_MIN })}
          value={password}
          onChange={(event) => setPassword(event.target.value)}
          error={fieldMessage(t, errors.password)}
        />
        <Button type="submit" disabled={pending} className="self-start">
          {t('auth.profile.credentials.submit')}
        </Button>
      </form>
    </ProfileSection>
  );
}
