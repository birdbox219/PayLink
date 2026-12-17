import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from "react";

type AnnouncerContextValue = {
  announcePolite: (message: string) => void;
  announceAssertive: (message: string) => void;
};

const LiveAnnouncerContext = createContext<AnnouncerContextValue>({
  announcePolite: () => {},
  announceAssertive: () => {},
});

export function LiveAnnouncerProvider({ children }: { children: ReactNode }) {
  const [politeText, setPoliteText] = useState("");
  const [assertiveText, setAssertiveText] = useState("");
  const politeTimer = useRef<number | undefined>(undefined);
  const assertiveTimer = useRef<number | undefined>(undefined);

  useEffect(() => {
    return () => {
      window.clearTimeout(politeTimer.current);
      window.clearTimeout(assertiveTimer.current);
    };
  }, []);

  const announcePolite = useCallback((message: string) => {
    window.clearTimeout(politeTimer.current);
    setPoliteText("");
    politeTimer.current = window.setTimeout(() => {
      setPoliteText(message);
    }, 30);
  }, []);

  const announceAssertive = useCallback((message: string) => {
    window.clearTimeout(assertiveTimer.current);
    setAssertiveText("");
    assertiveTimer.current = window.setTimeout(() => {
      setAssertiveText(message);
    }, 30);
  }, []);

  return (
    <LiveAnnouncerContext.Provider value={{ announcePolite, announceAssertive }}>
      {children}
      <div
        aria-live="polite"
        aria-atomic="true"
        className="visually-hidden"
        data-testid="live-announcer-polite"
      >
        {politeText}
      </div>
      <div
        role="alert"
        aria-live="assertive"
        aria-atomic="true"
        className="visually-hidden"
        data-testid="live-announcer-assertive"
      >
        {assertiveText}
      </div>
    </LiveAnnouncerContext.Provider>
  );
}

export function useLiveAnnouncer(): AnnouncerContextValue {
  return useContext(LiveAnnouncerContext);
}
