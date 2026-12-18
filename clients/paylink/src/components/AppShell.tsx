import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { logoutSession } from "../lib/apiClient";
import { getRoleHomePath, hasAnyRole, loadSession, subscribeSession } from "../lib/session";
import type { AuthRole, AuthSession } from "../lib/types";
import { LiveAnnouncerProvider } from "./LiveAnnouncer";

export type NavRoute = {
  id: "auth" | "wallet" | "pay" | "agent" | "support" | "admin";
  href: string;
  label: string;
  roles?: AuthRole[];
};

const NAV_ROUTES: NavRoute[] = [
  { id: "wallet", href: "/wallet.html", label: "Wallet", roles: ["Customer", "Agent"] },
  { id: "pay", href: "/pay.html", label: "Pay Bill", roles: ["Customer"] },
  { id: "agent", href: "/agent.html", label: "Agent", roles: ["Agent"] },
  { id: "support", href: "/support.html", label: "Support", roles: ["Support", "Admin"] },
  { id: "admin", href: "/admin.html", label: "Admin", roles: ["Admin", "Auditor"] },
];

type AppShellProps = {
  currentPage: NavRoute["id"];
  requiredRoles?: AuthRole[];
  children: (session: AuthSession | null) => ReactNode;
};

export function AppShell({ currentPage, requiredRoles, children }: AppShellProps) {
  const [session, setSession] = useState<AuthSession | null>(() => loadSession());
  const [isWide, setIsWide] = useState(false);
  const headerRef = useRef<HTMLElement | null>(null);
  const innerRef = useRef<HTMLDivElement | null>(null);
  const menuRef = useRef<HTMLUListElement | null>(null);

  useEffect(() => {
    const sync = () => setSession(loadSession());
    window.addEventListener("pageshow", sync);
    const unsubscribe = subscribeSession(sync);
    return () => { unsubscribe(); window.removeEventListener("pageshow", sync); };
  }, []);

  // Conditional popover polyfill per Modern Web Guidance
  useEffect(() => {
    if (typeof HTMLElement !== "undefined" && !Object.hasOwn(HTMLElement.prototype, "popover")) {
      void import("@oddbird/popover-polyfill");
    }
  }, []);

  // Measure header inner width with ResizeObserver so narrow layout collapses to native popover
  useEffect(() => {
    const header = headerRef.current;
    const inner = innerRef.current;
    const menu = menuRef.current;
    if (!header || !inner || !menu || typeof ResizeObserver === "undefined") return;

    let lastHeaderWidth = 0;

    const measure = () => {
      const wasOpen = menu.matches(":popover-open");
      if (wasOpen && typeof menu.hidePopover === "function") {
        try {
          menu.hidePopover();
        } catch {
          // Ignore when unsupported
        }
      }

      header.classList.add("is-wide");
      menu.removeAttribute("popover");
      const fits = inner.scrollWidth <= inner.clientWidth + 1;

      if (!fits) {
        header.classList.remove("is-wide");
        menu.setAttribute("popover", "auto");
        if (wasOpen && typeof menu.showPopover === "function") {
          try {
            menu.showPopover();
          } catch {
            // Ignore when unsupported
          }
        }
      }
      lastHeaderWidth = header.clientWidth;
    };

    const observer = new ResizeObserver(() => {
      const currentlyWide = header.classList.contains("is-wide");
      if (currentlyWide || header.clientWidth > lastHeaderWidth) {
        measure();
        setIsWide(header.classList.contains("is-wide"));
      }
    });

    measure();
    setIsWide(header.classList.contains("is-wide"));
    observer.observe(header);
    observer.observe(menu);

    return () => observer.disconnect();
  }, [session]);

  const visibleLinks = useMemo(() => {
    if (!session) {
      return [{ id: "auth" as const, href: "/index.html", label: "Sign In" }];
    }
    return NAV_ROUTES.filter((route) => hasAnyRole(session, route.roles));
  }, [session]);

  const requiresAuth = Boolean(requiredRoles && requiredRoles.length > 0);
  const authorized = !requiresAuth || hasAnyRole(session, requiredRoles);

  return (
    <LiveAnnouncerProvider>
      <div className="app-layout">
        <header ref={headerRef} className={`site-header${isWide ? " is-wide" : ""}`}>
          <a href="#main-content" className="skip-link visually-hidden">
            Skip to main content
          </a>
          <div ref={innerRef} className="header-inner">
            <a className="brand-link" href={session ? getRoleHomePath(session.role) : "/index.html"}>
              <span className="brand-mark" aria-hidden="true">
                P
              </span>
              <span>PayLink</span>
            </a>

            <nav className="site-nav" aria-label="Primary">
              <button
                className="menu-button"
                type="button"
                popoverTarget="paylink-site-menu"
                popoverTargetAction="toggle"
                aria-controls="paylink-site-menu"
              >
                <svg width="18" height="18" viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="2.2">
                  <path d="M4 7h16M4 12h16M4 17h16" />
                </svg>
                <span>Menu</span>
              </button>

              <ul ref={menuRef} id="paylink-site-menu" className="site-menu" popover="auto">
                {visibleLinks.map((route) => (
                  <li key={route.id}>
                    <a
                      href={route.href}
                      aria-current={currentPage === route.id ? "page" : undefined}
                    >
                      {route.label}
                    </a>
                  </li>
                ))}
                {session && (
                  <>
                    <li>
                      <span className="nav-user-meta">
                        {session.role === "Customer" || session.role === "Agent"
                          ? `${session.role} · ${session.kycTier}`
                          : session.role}
                      </span>
                    </li>
                    <li>
                      <button type="button" onClick={() => void logoutSession()}>
                        Sign Out
                      </button>
                    </li>
                  </>
                )}
              </ul>
            </nav>
          </div>
        </header>

        <main key={session?.userId} id="main-content" tabIndex={-1} className="main-container">
          {!session && requiresAuth ? (
            <section className="card card-accent" aria-labelledby="auth-required-heading">
              <span className="eyebrow">Authentication Required</span>
              <h1 id="auth-required-heading">Sign in to access PayLink</h1>
              <p className="muted">
                This page requires an authenticated {requiredRoles?.join(" or ")} session.
              </p>
              <a
                className="btn btn-primary"
                href={`/index.html?next=${encodeURIComponent(window.location.pathname)}`}
              >
                Go to Sign In
              </a>
            </section>
          ) : !authorized && session ? (
            <section className="card" aria-labelledby="forbidden-heading">
              <span className="eyebrow">Access Restricted</span>
              <h1 id="forbidden-heading">Role not permitted on this page</h1>
              <p className="muted">
                You are signed in as <strong>{session.role}</strong>. This screen is restricted to{" "}
                {requiredRoles?.join(", ")}.
              </p>
              <a className="btn btn-primary" href={getRoleHomePath(session.role)}>
                Return to your workspace
              </a>
            </section>
          ) : (
            children(session)
          )}
        </main>

        <footer className="site-footer">
          <div className="footer-inner">
            <span>PayLink · Bill Payments &amp; Digital Wallet</span>
            <span>All balances, fees, and receipts are processed in Egyptian Pounds (EGP).</span>
          </div>
        </footer>
      </div>
    </LiveAnnouncerProvider>
  );
}
