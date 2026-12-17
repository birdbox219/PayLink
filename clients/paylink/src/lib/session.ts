import type { AuthRole, AuthSession, AuthTokenResponse } from "./types";

const SESSION_KEY = "paylink.session.v1";

type SessionListener = (session: AuthSession | null) => void;
const listeners = new Set<SessionListener>();

function isValidSessionShape(value: unknown): value is AuthSession {
  if (!value || typeof value !== "object") return false;
  const candidate = value as Partial<AuthSession>;
  return (
    typeof candidate.accessToken === "string" &&
    candidate.accessToken.length > 0 &&
    typeof candidate.refreshToken === "string" &&
    typeof candidate.userId === "string" &&
    typeof candidate.role === "string"
  );
}

export function loadSession(): AuthSession | null {
  try {
    const raw = window.localStorage.getItem(SESSION_KEY);
    if (!raw) return null;
    const parsed: unknown = JSON.parse(raw);
    return isValidSessionShape(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

export function saveSession(tokens: AuthTokenResponse): AuthSession {
  const session: AuthSession = { ...tokens };
  window.localStorage.setItem(SESSION_KEY, JSON.stringify(session));
  listeners.forEach((listener) => listener(session));
  return session;
}

export function clearSession(): void {
  window.localStorage.removeItem(SESSION_KEY);
  listeners.forEach((listener) => listener(null));
}

export function subscribeSession(listener: SessionListener): () => void {
  listeners.add(listener);
  const onStorage = (event: StorageEvent) => {
    if (event.key === SESSION_KEY) {
      listener(loadSession());
    }
  };
  window.addEventListener("storage", onStorage);
  return () => {
    listeners.delete(listener);
    window.removeEventListener("storage", onStorage);
  };
}

export function getRoleHomePath(role: AuthRole): string {
  switch (role) {
    case "Customer":
      return "/wallet.html";
    case "Agent":
      return "/agent.html";
    case "Support":
      return "/support.html";
    case "Admin":
    case "Auditor":
      return "/admin.html";
  }
}

export function hasAnyRole(session: AuthSession | null, allowed?: AuthRole[]): boolean {
  if (!session) return false;
  if (!allowed || allowed.length === 0) return true;
  return allowed.includes(session.role);
}
