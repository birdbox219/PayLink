import type { AuthRole, AuthSession, AuthTokenResponse } from "./types";

const SESSION_KEY = "paylink.session.v2";
let memory: AuthSession | null = null;
localStorage.removeItem("paylink.session.v1");
localStorage.removeItem("paylink.recent-payments.v1");
for (const key of Object.keys(localStorage)) {
  if (key.startsWith("paylink.idem.")) localStorage.removeItem(key);
}

type SessionListener = (session: AuthSession | null) => void;
const listeners = new Set<SessionListener>();

function isValidSessionShape(value: unknown): value is AuthSession {
  if (!value || typeof value !== "object") return false;
  const candidate = value as Partial<AuthSession>;
  return (
    candidate.tokenType === "Cookie" &&
    typeof candidate.accessTokenExpiresAt === "string" &&
    typeof candidate.userId === "string" &&
    typeof candidate.role === "string"
  );
}

export function loadSession(): AuthSession | null {
  try {
    if (memory) return memory;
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
  // Browser credentials are HttpOnly. Bearer clients can only retain credentials in memory.
  memory = session.tokenType === "Cookie" ? null : session;
  if (!memory) {
    const { userId, role, status, kycTier, tokenType, accessTokenExpiresAt, refreshTokenExpiresAt } = session;
    localStorage.setItem(SESSION_KEY, JSON.stringify({ userId, role, status, kycTier, tokenType, accessTokenExpiresAt, refreshTokenExpiresAt }));
  }
  listeners.forEach((listener) => listener(session));
  return session;
}

export function clearSession(): void {
  memory = null;
  window.localStorage.removeItem(SESSION_KEY);
  for (const key of Object.keys(sessionStorage)) if (key.startsWith("paylink.")) sessionStorage.removeItem(key);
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
