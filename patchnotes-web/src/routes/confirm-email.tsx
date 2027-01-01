import { createFileRoute } from "@tanstack/react-router";
import { seoHead } from "../seo";

export const Route = createFileRoute("/confirm-email")({
  head: () => ({
    ...seoHead({
      title: "Confirm email | My Release Notes",
      description: "Confirm your new email address.",
      path: "/confirm-email",
      noindex: true,
    }),
  }),
});
