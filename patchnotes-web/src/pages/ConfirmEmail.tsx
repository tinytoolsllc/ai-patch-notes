import { useStytch, useStytchUser } from "@stytch/react";
import { useNavigate } from "@tanstack/react-router";
import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api/client";
import { Button, Container } from "../components/ui";

type Status = "working" | "done" | "invalid" | "incomplete";

const MESSAGES: Record<Status, { title: string; text: string }> = {
  working: { title: "Confirming your email...", text: "This only takes a moment." },
  done: { title: "Email updated", text: "Use your new address the next time you sign in." },
  invalid: {
    title: "This link doesn't work",
    text: "It may have expired or already been used. You can send a new one from Settings.",
  },
  incomplete: {
    title: "Almost there",
    text: "Your new address is confirmed, but we couldn't finish switching to it.",
  },
};

/** Where the link sent by ChangeEmail lands. */
export function ConfirmEmail() {
  const stytch = useStytch();
  const { user, isInitialized } = useStytchUser();
  const navigate = useNavigate();
  const [token] = useState(() => new URLSearchParams(window.location.search).get("token"));
  const [status, setStatus] = useState<Status>(token ? "working" : "invalid");
  const started = useRef(false);

  const finish = useCallback(async () => {
    setStatus("working");
    try {
      await api.post("/users/me/confirm-email-change");
      setStatus("done");
    } catch (err) {
      console.error("Email change failed:", err);
      setStatus("incomplete");
    }
  }, []);

  useEffect(
    function confirmEmail() {
      if (!isInitialized || !token || started.current) return;

      if (!user) {
        // Keep the link, so the change continues after signing in
        const returnUrl = window.location.pathname + window.location.search;
        void navigate({ to: "/login", search: { returnUrl }, replace: true });
        return;
      }

      // The link works once, and following it changes `user`, which runs this effect again
      started.current = true;
      void (async () => {
        try {
          await stytch.magicLinks.authenticate(token, {
            session_duration_minutes: 43200, // 30 days
          });
        } catch (err) {
          console.error("Email confirmation failed:", err);
          setStatus("invalid");
          return;
        }
        await finish();
      })();
    },
    [stytch, token, user, isInitialized, navigate, finish],
  );

  const { title, text } = MESSAGES[status];

  return (
    <Container>
      <div className="flex min-h-screen flex-col items-center justify-center text-center">
        <h1 className="text-2xl font-bold text-text-primary">{title}</h1>
        <p className="mt-2 mb-4 text-text-secondary">{text}</p>
        {status === "incomplete" && <Button onClick={() => void finish()}>Try again</Button>}
        {(status === "done" || status === "invalid") && (
          <Button onClick={() => void navigate({ to: "/settings" })}>Back to Settings</Button>
        )}
      </div>
    </Container>
  );
}
