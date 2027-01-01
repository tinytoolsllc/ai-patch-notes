import { useStytch } from "@stytch/react";
import { useState } from "react";
import { Button, Input } from "../ui";

/** Shows the account's email address and sends a confirmation link to a new one. */
export function ChangeEmail({ currentEmail }: { currentEmail?: string | null }) {
  const stytch = useStytch();
  const [editing, setEditing] = useState(false);
  const [newEmail, setNewEmail] = useState("");
  const [status, setStatus] = useState<"idle" | "sending" | "sent" | "failed">("idle");

  const sendLink = async () => {
    setStatus("sending");
    const url = `${window.location.origin}/confirm-email`;
    try {
      // For a signed-in user, Stytch adds the address to their account once they follow the link
      await stytch.magicLinks.email.send(newEmail.trim(), {
        login_magic_link_url: url,
        signup_magic_link_url: url,
      });
      setStatus("sent");
    } catch (err) {
      console.error("Failed to send confirmation email:", err);
      setStatus("failed");
    }
  };

  const close = () => {
    setEditing(false);
    setNewEmail("");
    setStatus("idle");
  };

  return (
    <div>
      <p className="text-sm font-medium text-text-primary mb-1.5">Email</p>
      <p className="text-sm text-text-secondary mb-2">{currentEmail ?? "No email set"}</p>

      {status === "sent" ? (
        <p role="status" className="text-sm text-emerald-600 dark:text-emerald-400">
          We sent a link to {newEmail.trim()}. Your email changes once you open it in this browser.
        </p>
      ) : editing ? (
        <form
          className="space-y-3"
          onSubmit={(e) => {
            e.preventDefault();
            void sendLink();
          }}
        >
          <Input
            label="New email address"
            type="email"
            required
            value={newEmail}
            onChange={(e) => {
              setNewEmail(e.target.value);
              setStatus("idle");
            }}
          />
          {status === "failed" && (
            <p role="alert" className="text-sm text-red-600 dark:text-red-400">
              We couldn't send the link. Check the address and try again.
            </p>
          )}
          <div className="flex items-center gap-3">
            <Button type="submit" disabled={status === "sending" || !newEmail.trim()}>
              {status === "sending" ? "Sending..." : "Send link"}
            </Button>
            <button
              type="button"
              onClick={close}
              className="text-sm text-text-tertiary hover:text-text-secondary"
            >
              Cancel
            </button>
          </div>
        </form>
      ) : (
        <button
          type="button"
          onClick={() => setEditing(true)}
          className="text-sm font-medium text-brand-600 hover:text-brand-700"
        >
          Change email
        </button>
      )}
    </div>
  );
}
