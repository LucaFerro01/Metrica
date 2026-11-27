import { Link } from '@tanstack/react-router';
import { useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, PageHeader, TextField } from '@/shared/ui';
import { registerAccount } from './accountApi';
import { goAfterSignIn } from './destination';
import type { LoginSearch } from './loginSearch';
import { failureCode } from './problem';
import { fieldMessage, type FieldError } from './fieldMessage';
import { DISPLAY_NAME_MAX, PASSWORD_MAX, PASSWORD_MIN } from './rules';

type Field = 'email' | 'displayName' | 'password';

const FIELD_OF_CODE: Record<string, Field | undefined> = {
  'email-in-use': 'email',
  'invalid-email': 'email',
  'invalid-display-name': 'displayName',
  'weak-password': 'password',
};

/**
 * Pagina Registrati (T13; REQ-022, AC-001): email, nome e password con la lunghezza minima indicata; ogni errore del
 * server per campo (`email-in-use`, `weak-password`, `invalid-display-name`, `invalid-email`) si associa al campo con
 * `aria-describedby`. Registrarsi apre anche la sessione di identity: poi si prosegue come dopo l'accesso.
 */
export function RegisterPage({ next, returnUrl }: LoginSearch) {
  const { t } = useTranslation();
  const submitting = useRef(false);
  const [email, setEmail] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [password, setPassword] = useState('');
  const [errors, setErrors] = useState<Partial<Record<Field, FieldError>>>({});
  const [formError, setFormError] = useState<'rate-limited' | 'generic'>();
  const [pending, setPending] = useState(false);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const trimmedEmail = email.trim();
    const trimmedName = displayName.trim();
    const local: Partial<Record<Field, FieldError>> = {};
    if (trimmedEmail === '') local.email = 'emailRequired';
    if (trimmedName === '') local.displayName = 'displayNameRequired';
    if (password.length < PASSWORD_MIN || password.length > PASSWORD_MAX) local.password = 'weak-password';
    setErrors(local);
    setFormError(undefined);
    if (Object.keys(local).length > 0) return;

    submitting.current = true;
    setPending(true);
    const result = await registerAccount(trimmedEmail, trimmedName, password);
    if (result.ok) {
      goAfterSignIn({ returnUrl, next });
      return;
    }
    submitting.current = false;
    setPending(false);
    const code = failureCode(result.failure);
    const field = code ? FIELD_OF_CODE[code] : undefined;
    if (code && field) {
      setErrors({ [field]: code });
      if (field === 'password') setPassword('');
    } else {
      setFormError(code === 'rate-limited' ? 'rate-limited' : 'generic');
    }
  }

  return (
    <>
      <PageHeader title={t('auth.register.title')} />
      <form noValidate onSubmit={(event) => void onSubmit(event)} className="flex flex-col gap-4">
        {formError ? (
          <p role="alert" className="rounded-lg border border-danger bg-surface p-3 text-sm text-danger">
            {t(`auth.register.failed.${formError}`)}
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
          label={t('auth.fields.displayName')}
          type="text"
          name="name"
          autoComplete="name"
          maxLength={DISPLAY_NAME_MAX}
          value={displayName}
          onChange={(event) => setDisplayName(event.target.value)}
          error={fieldMessage(t, errors.displayName)}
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
        <Button type="submit" disabled={pending}>
          {t('auth.register.submit')}
        </Button>
      </form>
      <p className="mt-6 text-sm text-muted">
        {t('auth.register.haveAccount')}{' '}
        <Link
          to="/accedi"
          search={{ next, returnUrl }}
          className="inline-flex min-h-11 items-center font-medium text-accent underline"
        >
          {t('auth.register.login')}
        </Link>
      </p>
    </>
  );
}
