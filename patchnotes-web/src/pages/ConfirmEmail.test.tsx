import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { server } from "../test/mocks/server";
import { render, screen, waitFor } from "../test/utils";
import { ConfirmEmail } from "./ConfirmEmail";

const mockNavigate = vi.fn();
const mockAuthenticate = vi.hoisted(() => vi.fn());
const mockStytchUser = vi.hoisted(() => vi.fn());

vi.mock("@tanstack/react-router", () => ({ useNavigate: () => mockNavigate }));

vi.mock("@stytch/react", () => {
  const client = { magicLinks: { authenticate: mockAuthenticate } };
  return {
    StytchProvider: ({ children }: { children: React.ReactNode }) => children,
    createStytchClient: vi.fn(),
    Products: {},
    useStytch: () => client,
    useStytchUser: mockStytchUser,
  };
});

const signedIn = () => ({ user: { user_id: "u" }, isInitialized: true });

function respondWith(...statuses: number[]) {
  const calls = vi.fn();
  server.use(
    http.post("*/users/me/confirm-email-change", () => {
      calls();
      const status = statuses.length > 1 ? statuses.shift() : statuses[0];
      return HttpResponse.json({}, { status });
    }),
  );
  return calls;
}

describe("ConfirmEmail", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.spyOn(console, "error").mockImplementation(() => {});
    window.history.replaceState(null, "", "/confirm-email?token=t1");
    mockAuthenticate.mockResolvedValue({});
    mockStytchUser.mockImplementation(signedIn);
  });

  it("confirms the address, using the link only once", async () => {
    const calls = respondWith(200);
    const { rerender } = render(<ConfirmEmail />);
    // Following the link gives Stytch a new user object, which runs the effect again
    rerender(<ConfirmEmail />);

    expect(await screen.findByText("Email updated")).toBeInTheDocument();
    expect(mockAuthenticate).toHaveBeenCalledTimes(1);
    expect(calls).toHaveBeenCalledTimes(1);
  });

  it("keeps the link when the user has to sign in first", () => {
    mockStytchUser.mockReturnValue({ user: null, isInitialized: true });
    render(<ConfirmEmail />);

    expect(mockNavigate).toHaveBeenCalledWith({
      to: "/login",
      search: { returnUrl: "/confirm-email?token=t1" },
      replace: true,
    });
    expect(mockAuthenticate).not.toHaveBeenCalled();
  });

  it("says so when the link is no longer valid, and changes nothing", async () => {
    const calls = respondWith(200);
    mockAuthenticate.mockRejectedValue(new Error("expired"));
    render(<ConfirmEmail />);

    expect(await screen.findByText("This link doesn't work")).toBeInTheDocument();
    expect(calls).not.toHaveBeenCalled();
  });

  it("can finish later without using the link again", async () => {
    respondWith(502, 200);
    const user = userEvent.setup();
    render(<ConfirmEmail />);

    await user.click(await screen.findByRole("button", { name: "Try again" }));

    await waitFor(() => expect(screen.getByText("Email updated")).toBeInTheDocument());
    expect(mockAuthenticate).toHaveBeenCalledTimes(1);
  });
});
