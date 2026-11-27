import { useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, TextField } from '@/shared/ui';
import { changePassword } from '../accountApi';
import { fieldMessage, type FieldError } from '../fieldMessage';
import { failureCode, type IdentityFailure } from '../problem';
import { PASSWORD_MAX, PASSWORD_MIN } from '../rules';
import { useSignOut } from '../useSignOut';
import { ProfileSection } from './ProfileSection';

/**
 * Cambio password (REQ-006, AC-010, DEC-018). A successo l'utente esce (gateway e identity) e torna all'accesso con un
 * messaggio: il cambio revoca tutti i token, compresi quelli di questa sessione.
 */
export function ChangePasswordSection({
  onUnauthenticated,
}: {
  onUnauthenticated: (failure: IdentityFailure) => boolean;
}) {
  const { t } = useTranslation();
  const { signOutAfterPasswordChange, failed: signOutFailed } = useSignOut();
  const submitting = useRef(false);
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [errors, setErrors] = useState<{ current?: FieldError; next?: FieldError }>({});
  const [formError, setFormError] = useState<'rate-limited' | 'generic'>();
  const [changed, setChanged] = useState(false);
  const [pending, setPending] = useState(false);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const local: { current?: FieldError; next?: FieldError } = {};
    if (current === '') local.current = 'currentPasswordRequired';
    if (next.length < PASSWORD_MIN || next.length > PASSWORD_MAX) local.next = 'weak-password';
    setErrors(local);
    setFormError(undefined);
    if (local.current || local.next) return;

    submitting.current = true;
    setPending(true);
    const result = await changePassword(current, next);
    if (result.ok) {
      setCurrent('');
      setNext('');
      setChanged(true);
      signOutAfterPasswordChange();
      return;
    }
    submitting.current = false;
    setPending(false);
    if (onUnauthenticated(result.failure)) return;
    const code = failureCode(result.failure);
    if (code === 'current-password-wrong') {
      setErrors({ current: 'current-password-wrong' });
      setCurrent('');
    } else if (code === 'weak-password') {
      setErrors({ next: 'weak-password' });
      setNext('');
    } else {
      setFormError(code === 'rate-limited' ? 'rate-limited' : 'generic');
    }
  }

  return (
    <ProfileSection title={t('auth.profile.password.title')}>
      {changed && signOutFailed ? (
        <p role="alert" className="text-sm text-danger">
          {t('auth.profile.password.signOutFailed')}
        </p>
      ) : (
        <form noValidate onSubmit={(event) => void onSubmit(event)} className="flex flex-col gap-4">
          <p className="text-sm text-muted">{t('auth.profile.password.note')}</p>
          {formError ? (
            <p role="alert" className="text-sm text-danger">
              {formError === 'rate-limited' ? t('auth.profile.rateLimited') : t('auth.profile.password.failed')}
            </p>
          ) : null}
          <TextField
            label={t('auth.profile.password.current')}
            type="password"
            name="currentPassword"
            autoComplete="current-password"
            value={current}
            onChange={(event) => setCurrent(event.target.value)}
            error={fieldMessage(t, errors.current)}
          />
          <TextField
            label={t('auth.profile.password.new')}
            type="password"
            name="newPassword"
            autoComplete="new-password"
            hint={t('auth.fields.passwordHint', { min: PASSWORD_MIN })}
            value={next}
            onChange={(event) => setNext(event.target.value)}
            error={fieldMessage(t, errors.next)}
          />
          <Button type="submit" disabled={pending} className="self-start">
            {t('auth.profile.password.submit')}
          </Button>
        </form>
      )}
    </ProfileSection>
  );
}
