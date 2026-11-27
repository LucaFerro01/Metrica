import { Link } from '@tanstack/react-router';
import { useId, useRef, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, buttonClassName, PageHeader, TextField } from '@/shared/ui';
import { loginWithPassword } from './accountApi';
import { goAfterSignIn } from './destination';
import type { LoginSearch } from './loginSearch';
import { failureCode } from './problem';
import { stravaStartUrl } from './returnUrl';
import { useStravaAvailable } from './useStravaAvailable';

type Failure = 'invalid-credentials' | 'rate-limited' | 'generic';

/**
 * Pagina Accedi (T13; REQ-022, DEC-003): email e password con errori generici (non dice se l'email esiste), «Accedi con
 * Strava» solo se identity lo offre, avvisi dall'indirizzo (valori fissi). Dopo l'accesso: navigazione a pagina intera
 * verso il `returnUrl` di identity (se è il suo punto di autorizzazione) o verso il login del gateway con `next`.
 */
export function LoginPage({ next, returnUrl, notice, error }: LoginSearch) {
  const { t } = useTranslation();
  const alertId = useId();
  const strava = useStravaAvailable();
  const submitting = useRef(false);
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [missing, setMissing] = useState<{ email?: boolean; password?: boolean }>({});
  const [failure, setFailure] = useState<Failure>();
  const [pending, setPending] = useState(false);

  async function onSubmit(event: FormEvent) {
    event.preventDefault();
    if (submitting.current) return;
    const trimmed = email.trim();
    const nextMissing = { email: trimmed === '', password: password === '' };
    setMissing(nextMissing);
    setFailure(undefined);
    if (nextMissing.email || nextMissing.password) return;

    submitting.current = true;
    setPending(true);
    const result = await loginWithPassword(trimmed, password);
    if (result.ok) {
      // Lascia il modulo bloccato: la pagina sta per essere sostituita.
      goAfterSignIn({ returnUrl, next });
      return;
    }
    submitting.current = false;
    setPending(false);
    setPassword('');
    const code = failureCode(result.failure);
    setFailure(code === 'invalid-credentials' || code === 'rate-limited' ? code : 'generic');
  }

  const described = failure ? [alertId] : [];
  return (
    <>
      <PageHeader title={t('auth.login.title')} />
      {notice ? (
        <p
          role={notice === 'password-changed' ? 'status' : 'alert'}
          className="mb-4 rounded-lg border border-border bg-surface p-3 text-sm"
        >
          {t(`auth.login.notice.${notice}`)}
        </p>
      ) : null}
      {error ? (
        <p role="alert" className="mb-4 rounded-lg border border-danger bg-surface p-3 text-sm text-danger">
          {t(`auth.login.error.${error}`)}
        </p>
      ) : null}
      <form noValidate onSubmit={(event) => void onSubmit(event)} className="flex flex-col gap-4">
        {failure ? (
          <p id={alertId} role="alert" className="rounded-lg border border-danger bg-surface p-3 text-sm text-danger">
            {t(`auth.login.failed.${failure}`)}
          </p>
        ) : null}
        <TextField
          label={t('auth.fields.email')}
          type="email"
          name="email"
          autoComplete="username"
          inputMode="email"
          autoCapitalize="none"
          spellCheck={false}
          value={email}
          onChange={(event) => setEmail(event.target.value)}
          error={missing.email ? t('auth.fieldErrors.emailRequired') : undefined}
          describedByIds={described}
        />
        <TextField
          label={t('auth.fields.password')}
          type="password"
          name="password"
          autoComplete="current-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
          error={missing.password ? t('auth.fieldErrors.passwordRequired') : undefined}
          describedByIds={described}
        />
        <Button type="submit" disabled={pending}>
          {t('auth.login.submit')}
        </Button>
      </form>
      {strava.data === true ? (
        // Navigazione a pagina intera (non una chiamata dell'app): identity manda a Strava e, al ritorno, al login del gateway.
        <a href={stravaStartUrl(next)} className={buttonClassName('secondary', 'mt-4 w-full')}>
          {t('auth.login.strava')}
        </a>
      ) : null}
      <p className="mt-6 text-sm text-muted">
        {t('auth.login.noAccount')}{' '}
        <Link
          to="/registrati"
          search={{ next, returnUrl }}
          className="inline-flex min-h-11 items-center font-medium text-accent underline"
        >
          {t('auth.login.register')}
        </Link>
      </p>
    </>
  );
}
