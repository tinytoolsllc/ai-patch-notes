import { createFileRoute } from "@tanstack/react-router";
import { seoHead } from "../seo";

export const Route = createFileRoute("/oauth/authorize")({
  head: () => ({
    ...seoHead({
      title: "Authorize | My Release Notes",
      description: "Approve access to your My Release Notes account.",
      path: "/oauth/authorize",
      noindex: true,
    }),
  }),
});
