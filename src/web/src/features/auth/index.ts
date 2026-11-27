// Interfaccia pubblica della feature di accesso: da fuori si importa solo da qui (`@/features/auth`).
export { bffLoginUrl, fetchSession, signOut, SignOutError, type Session } from './authApi';
export { LoginPage } from './LoginPage';
export { parseLoginSearch, type LoginNotice, type LoginSearch } from './loginSearch';
export { sanitizeNext } from './next';
export { parseProfileSearch, type ProfileError, type ProfileSearch } from './profileSearch';
export { ProfilePage } from './profile/ProfilePage';
export { RegisterPage } from './RegisterPage';
export { safeIdentityReturnUrl } from './returnUrl';
export { sessionQueryKey, sessionQueryOptions } from './session';
export { sessionGuard } from './sessionGuard';
export { useSession } from './useSession';
export { useSessionWatcher } from './useSessionWatcher';
export { useSignOut } from './useSignOut';
