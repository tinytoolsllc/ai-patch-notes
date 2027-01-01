import { createLazyFileRoute } from "@tanstack/react-router";
import { Authorize } from "../pages/Authorize";

export const Route = createLazyFileRoute("/oauth/authorize")({
  component: Authorize,
});
