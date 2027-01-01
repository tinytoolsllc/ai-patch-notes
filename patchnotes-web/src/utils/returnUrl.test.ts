import { safeReturnUrl } from "./returnUrl";

describe("safeReturnUrl", () => {
  it.each(["/", "/watchlist", "/oauth/authorize?client_id=a&state=b"])("allows %s", (url) => {
    expect(safeReturnUrl(url)).toBe(url);
  });

  it.each(["//evil.com", "/\\evil.com", "https://evil.com", "javascript:alert(1)", "", null])(
    "rejects %s",
    (url) => {
      expect(safeReturnUrl(url)).toBeUndefined();
    },
  );
});
