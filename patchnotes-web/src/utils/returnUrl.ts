/**
 * Where to send the user after signing in. Only paths on this site are allowed: browsers treat
 * "//host" and "/\host" as another site, so a leading slash alone is not enough.
 */
export function safeReturnUrl(value: string | null | undefined): string | undefined {
  return value && /^\/(?![/\\])/.test(value) ? value : undefined;
}
