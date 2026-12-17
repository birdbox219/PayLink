import { useRef, useState, type FormEvent } from "react";
import { useLiveAnnouncer } from "../../components/LiveAnnouncer";
import { apiJson, apiVoid } from "../../lib/apiClient";
import { useAccessibleForm } from "../../lib/formA11y";
import { formatEgp } from "../../lib/money";
import { getRoleHomePath, saveSession } from "../../lib/session";
import type { AuthSession, AuthTokenResponse, RegisterResponse } from "../../lib/types";

type AuthTab = "signin" | "register" | "recover";

function resolveSafeNextPath(roleHome: string): string {
  const params = new URLSearchParams(window.location.search);
  const next = params.get("next");
  if (next && next.startsWith("/") && !next.startsWith("//") && next !== "/index.html") {
    return next;
  }
  return roleHome;
}

export function AuthPage({
  session,
  onNavigate = (url) => window.location.assign(url),
}: {
  session: AuthSession | null;
  onNavigate?: (url: string) => void;
}) {
  const { announcePolite, announceAssertive } = useLiveAnnouncer();
  const [tab, setTab] = useState<AuthTab>("signin");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState(() => {
    const reason = new URLSearchParams(window.location.search).get("reason");
    return reason === "session_expired" ? "Your previous session expired. Sign in again to continue." : "";
  });

  // Sign-in state
  const [identifier, setIdentifier] = useState("");
  const [loginPassword, setLoginPassword] = useState("");
  const [showLoginPassword, setShowLoginPassword] = useState(false);

  // Register state
  const [regName, setRegName] = useState("");
  const [regEmail, setRegEmail] = useState("");
  const [regPhone, setRegPhone] = useState("");
  const [regPassword, setRegPassword] = useState("");
  const [showRegPassword, setShowRegPassword] = useState(false);
  const [registered, setRegistered] = useState<RegisterResponse | null>(null);

  // Password recovery state
  const [resetAddress, setResetAddress] = useState("");
  const [resetToken, setResetToken] = useState("");
  const [resetNewPassword, setResetNewPassword] = useState("");

  const signInFormRef = useRef<HTMLFormElement | null>(null);
  const registerFormRef = useRef<HTMLFormElement | null>(null);
  const resetReqFormRef = useRef<HTMLFormElement | null>(null);
  const resetConfirmFormRef = useRef<HTMLFormElement | null>(null);
  useAccessibleForm(signInFormRef);
  useAccessibleForm(registerFormRef);
  useAccessibleForm(resetReqFormRef);
  useAccessibleForm(resetConfirmFormRef);

  function switchTab(nextTab: AuthTab) {
    setTab(nextTab);
    setError("");
    setNotice("");
  }

  async function handleSignIn(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const tokens = await apiJson<AuthTokenResponse>("/api/auth/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ identifier: identifier.trim(), password: loginPassword }),
      });
      saveSession(tokens);
      const target = resolveSafeNextPath(getRoleHomePath(tokens.role));
      announcePolite(`Signed in as ${tokens.role}. Redirecting.`);
      onNavigate(target);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Sign in failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleRegister(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const created = await apiJson<RegisterResponse>("/api/auth/register", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          name: regName.trim(),
          email: regEmail.trim(),
          phone: regPhone.trim(),
          password: regPassword,
        }),
      });
      setRegistered(created);
      setIdentifier(created.email);
      const msg = `Account created for ${created.name} (${created.kycLevel} tier, wallet ${formatEgp(created.wallet.availableBalance)}).`;
      setNotice(msg);
      announcePolite(msg);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Registration failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleResetRequest(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const result = await apiJson<{ message: string }>("/api/auth/password-reset/requests", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ address: resetAddress.trim() }),
      });
      setNotice(result.message);
      announcePolite(result.message);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Password reset request failed.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  async function handleResetConfirm(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError("");
    setNotice("");
    try {
      await apiVoid("/api/auth/password-reset/confirm", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ token: resetToken.trim(), newPassword: resetNewPassword }),
      });
      const msg = "Password updated and previous sessions revoked. You may sign in now.";
      setNotice(msg);
      announcePolite(msg);
      setResetToken("");
      setResetNewPassword("");
      setTab("signin");
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : "Could not confirm password reset.";
      setError(msg);
      announceAssertive(msg);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div style={{ maxWidth: "42rem", marginInline: "auto" }}>
      <header className="page-hero">
        <span className="eyebrow">Egyptian EGP Wallet &amp; Bill Payment Platform</span>
        <h1>PayLink Account Access</h1>
        <p className="muted">
          Sign in to manage your EGP wallet, pay bills with transparent held-vs-paid settlement, or access agent and staff operations.
        </p>
      </header>

      {session && (
        <section className="card card-accent" aria-labelledby="active-session-h">
          <h2 id="active-session-h">Active Session</h2>
          <p>
            Signed in as <strong>{session.role}</strong> ({session.kycTier} tier, {session.status}).
          </p>
          <a className="btn btn-primary" href={getRoleHomePath(session.role)}>
            Continue to {session.role} workspace
          </a>
        </section>
      )}

      <div className="tab-bar" role="tablist" aria-label="Account access modes">
        <button
          type="button"
          role="tab"
          aria-selected={tab === "signin"}
          className="tab-btn"
          onClick={() => switchTab("signin")}
        >
          Sign In
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={tab === "register"}
          className="tab-btn"
          onClick={() => switchTab("register")}
        >
          Register
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={tab === "recover"}
          className="tab-btn"
          onClick={() => switchTab("recover")}
        >
          Password Recovery
        </button>
      </div>

      {error && (
        <div role="alert" className="banner banner-error">
          {error}
        </div>
      )}
      {notice && (
        <div role="status" className="banner banner-status">
          {notice}
        </div>
      )}

      {tab === "signin" && (
        <section className="card" aria-labelledby="signin-heading">
          <h2 id="signin-heading">Sign In</h2>
          <form ref={signInFormRef} className="form-stack" onSubmit={(e) => void handleSignIn(e)}>
            <div className="field">
              <label htmlFor="login-identifier">Email or Egyptian Mobile Number</label>
              <span id="login-id-hint" className="field-hint">
                Example: you@example.com or 01012345678
              </span>
              <input
                id="login-identifier"
                name="identifier"
                type="text"
                autoComplete="username"
                autoCapitalize="none"
                spellCheck={false}
                required
                aria-describedby="login-id-hint"
                data-error="login-id-err"
                value={identifier}
                onChange={(e) => setIdentifier(e.target.value)}
              />
              <span id="login-id-err" className="field-error">
                Enter your registered email address or mobile phone.
              </span>
            </div>

            <div className="field">
              <label htmlFor="login-password">Password</label>
              <div className="password-row">
                <input
                  id="login-password"
                  name="password"
                  type={showLoginPassword ? "text" : "password"}
                  autoComplete="current-password"
                  required
                  minLength={8}
                  data-error="login-pw-err"
                  value={loginPassword}
                  onChange={(e) => setLoginPassword(e.target.value)}
                />
                <button
                  type="button"
                  className="btn"
                  aria-pressed={showLoginPassword}
                  aria-label={showLoginPassword ? "Hide password" : "Show password"}
                  onClick={() => setShowLoginPassword((prev) => !prev)}
                >
                  {showLoginPassword ? "Hide" : "Show"}
                </button>
              </div>
              <span id="login-pw-err" className="field-error">
                Password must be at least 8 characters.
              </span>
            </div>

            <div className="button-row">
              <button type="submit" className="btn btn-primary" disabled={busy}>
                {busy ? "Signing in..." : "Sign In"}
              </button>
            </div>
          </form>
        </section>
      )}

      {tab === "register" && (
        <section className="card" aria-labelledby="register-heading">
          <h2 id="register-heading">Create Customer Account</h2>
          <form ref={registerFormRef} className="form-stack" onSubmit={(e) => void handleRegister(e)}>
            <div className="field">
              <label htmlFor="reg-name">Full Name</label>
              <input
                id="reg-name"
                name="name"
                type="text"
                autoComplete="name"
                maxLength={120}
                required
                data-error="reg-name-err"
                value={regName}
                onChange={(e) => setRegName(e.target.value)}
              />
              <span id="reg-name-err" className="field-error">
                Enter your full name.
              </span>
            </div>

            <div className="field">
              <label htmlFor="reg-email">Email Address</label>
              <span id="reg-email-hint" className="field-hint">
                Format: name@example.com
              </span>
              <input
                id="reg-email"
                name="email"
                type="email"
                autoComplete="email"
                autoCapitalize="none"
                spellCheck={false}
                required
                aria-describedby="reg-email-hint"
                data-error="reg-email-err"
                value={regEmail}
                onChange={(e) => setRegEmail(e.target.value)}
              />
              <span id="reg-email-err" className="field-error">
                Enter a valid email address.
              </span>
            </div>

            <div className="field">
              <label htmlFor="reg-phone">Egyptian Mobile Number</label>
              <span id="reg-phone-hint" className="field-hint">
                Accepted formats: 01012345678, +201012345678, or 00201012345678
              </span>
              <input
                id="reg-phone"
                name="phone"
                type="tel"
                inputMode="tel"
                autoComplete="tel"
                required
                aria-describedby="reg-phone-hint"
                data-error="reg-phone-err"
                value={regPhone}
                onChange={(e) => setRegPhone(e.target.value)}
              />
              <span id="reg-phone-err" className="field-error">
                Enter a valid Egyptian mobile number.
              </span>
            </div>

            <div className="field">
              <label htmlFor="reg-password">Password</label>
              <span id="reg-pw-hint" className="field-hint">
                Minimum 8 characters (up to 128 characters).
              </span>
              <div className="password-row">
                <input
                  id="reg-password"
                  name="password"
                  type={showRegPassword ? "text" : "password"}
                  autoComplete="new-password"
                  required
                  minLength={8}
                  maxLength={128}
                  aria-describedby="reg-pw-hint"
                  data-error="reg-pw-err"
                  value={regPassword}
                  onChange={(e) => setRegPassword(e.target.value)}
                />
                <button
                  type="button"
                  className="btn"
                  aria-pressed={showRegPassword}
                  aria-label={showRegPassword ? "Hide password" : "Show password"}
                  onClick={() => setShowRegPassword((prev) => !prev)}
                >
                  {showRegPassword ? "Hide" : "Show"}
                </button>
              </div>
              <span id="reg-pw-err" className="field-error">
                Password must be between 8 and 128 characters.
              </span>
            </div>

            <div className="button-row">
              <button type="submit" className="btn btn-primary" disabled={busy}>
                {busy ? "Creating account..." : "Create Account"}
              </button>
            </div>
          </form>

          {registered && (
            <div className="banner banner-info" style={{ marginTop: "1rem" }}>
              <div>
                Wallet <span className="mono">{registered.wallet.walletId}</span> provisioned in{" "}
                {registered.wallet.currency} ({registered.kycLevel} tier).
              </div>
              <button
                type="button"
                className="btn btn-secondary"
                style={{ marginTop: "0.5rem" }}
                onClick={() => setTab("signin")}
              >
                Proceed to Sign In
              </button>
            </div>
          )}
        </section>
      )}

      {tab === "recover" && (
        <div className="form-stack">
          <section className="card" aria-labelledby="recover-req-h">
            <h2 id="recover-req-h">1. Request Password Reset Token</h2>
            <form ref={resetReqFormRef} className="form-stack" onSubmit={(e) => void handleResetRequest(e)}>
              <div className="field">
                <label htmlFor="reset-address">Registered Email or Phone</label>
                <input
                  id="reset-address"
                  name="address"
                  type="text"
                  autoComplete="username"
                  required
                  value={resetAddress}
                  onChange={(e) => setResetAddress(e.target.value)}
                />
              </div>
              <div className="button-row">
                <button type="submit" className="btn btn-secondary" disabled={busy}>
                  {busy ? "Sending..." : "Request Reset"}
                </button>
              </div>
            </form>
          </section>

          <section className="card" aria-labelledby="recover-confirm-h">
            <h2 id="recover-confirm-h">2. Confirm Reset with Single-Use Token</h2>
            <form ref={resetConfirmFormRef} className="form-stack" onSubmit={(e) => void handleResetConfirm(e)}>
              <div className="field">
                <label htmlFor="reset-token">Reset Token</label>
                <input
                  id="reset-token"
                  name="token"
                  type="text"
                  autoComplete="one-time-code"
                  required
                  value={resetToken}
                  onChange={(e) => setResetToken(e.target.value)}
                />
              </div>
              <div className="field">
                <label htmlFor="reset-new-password">New Password (8+ characters)</label>
                <input
                  id="reset-new-password"
                  name="newPassword"
                  type="password"
                  autoComplete="new-password"
                  minLength={8}
                  maxLength={128}
                  required
                  value={resetNewPassword}
                  onChange={(e) => setResetNewPassword(e.target.value)}
                />
              </div>
              <div className="button-row">
                <button type="submit" className="btn btn-primary" disabled={busy}>
                  {busy ? "Updating..." : "Confirm New Password"}
                </button>
              </div>
            </form>
          </section>
        </div>
      )}
    </div>
  );
}
