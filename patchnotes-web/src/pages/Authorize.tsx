import { IdentityProvider, useStytchUser } from "@stytch/react";
import { useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo } from "react";
import { getStytchPresentation } from "../auth/stytch";
import { useTheme } from "../components/theme";

/**
 * The Authorization URL for Stytch Connected Apps: where the admin CLI sends the browser to sign
 * in. Stytch's component reads the OAuth parameters from the page URL, asks for consent and
 * redirects back to the CLI.
 */
export function Authorize() {
  const { user, isInitialized } = useStytchUser();
  const navigate = useNavigate();
  const { resolvedTheme } = useTheme();
  const presentation = useMemo(
    () => getStytchPresentation(resolvedTheme === "dark"),
    [resolvedTheme],
  );

  const needsSignIn = isInitialized && !user;

  useEffect(
    function signInFirst() {
      if (!needsSignIn) return;
      // Keep the OAuth parameters, so approval continues after signing in
      const returnUrl = window.location.pathname + window.location.search;
      void navigate({ to: "/login", search: { returnUrl }, replace: true });
    },
    [needsSignIn, navigate],
  );

  return (
    <main className="min-h-screen flex items-center justify-center bg-surface-secondary px-4">
      {user ? (
        <IdentityProvider presentation={presentation} />
      ) : (
        <div className="animate-pulse text-text-tertiary">Loading...</div>
      )}
    </main>
  );
}
