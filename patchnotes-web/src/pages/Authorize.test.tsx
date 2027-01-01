import { render, screen } from "../test/utils";
import { Authorize } from "./Authorize";

const mockNavigate = vi.fn();
const mockStytchUser = vi.hoisted(() => vi.fn());

vi.mock("@tanstack/react-router", () => ({
  useNavigate: () => mockNavigate,
}));

vi.mock("@stytch/react", () => ({
  StytchProvider: ({ children }: { children: React.ReactNode }) => children,
  createStytchClient: vi.fn(),
  Products: {},
  useStytchUser: mockStytchUser,
  IdentityProvider: () => <div>consent screen</div>,
}));

describe("Authorize", () => {
  beforeEach(() => {
    mockNavigate.mockClear();
    window.history.replaceState(null, "", "/oauth/authorize?client_id=cli&state=s1");
  });

  it("shows the consent screen to a signed-in user", () => {
    mockStytchUser.mockReturnValue({ user: { user_id: "u" }, isInitialized: true });
    render(<Authorize />);
    expect(screen.getByText("consent screen")).toBeInTheDocument();
    expect(mockNavigate).not.toHaveBeenCalled();
  });

  it("sends a signed-out user to sign in, keeping the OAuth parameters", () => {
    mockStytchUser.mockReturnValue({ user: null, isInitialized: true });
    render(<Authorize />);
    expect(mockNavigate).toHaveBeenCalledWith({
      to: "/login",
      search: { returnUrl: "/oauth/authorize?client_id=cli&state=s1" },
      replace: true,
    });
  });

  it("waits until the session is known", () => {
    mockStytchUser.mockReturnValue({ user: null, isInitialized: false });
    render(<Authorize />);
    expect(mockNavigate).not.toHaveBeenCalled();
    expect(screen.queryByText("consent screen")).not.toBeInTheDocument();
  });
});
