import userEvent from "@testing-library/user-event";
import { render, screen } from "../../test/utils";
import { ChangeEmail } from "./ChangeEmail";

const mockSend = vi.hoisted(() => vi.fn());

vi.mock("@stytch/react", () => ({
  StytchProvider: ({ children }: { children: React.ReactNode }) => children,
  createStytchClient: vi.fn(),
  Products: {},
  useStytch: () => ({ magicLinks: { email: { send: mockSend } } }),
}));

describe("ChangeEmail", () => {
  beforeEach(() => {
    mockSend.mockReset();
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  it("sends a link to the new address", async () => {
    mockSend.mockResolvedValue({});
    const user = userEvent.setup();
    render(<ChangeEmail currentEmail="old@example.com" />);
    expect(screen.getByText("old@example.com")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Change email" }));
    await user.type(screen.getByLabelText("New email address"), "new@example.com{Enter}");

    expect(await screen.findByRole("status")).toHaveTextContent("new@example.com");
    expect(mockSend).toHaveBeenCalledWith(
      "new@example.com",
      expect.objectContaining({ login_magic_link_url: `${window.location.origin}/confirm-email` }),
    );
  });

  it("lets the user correct the address when sending fails", async () => {
    mockSend.mockRejectedValue(new Error("no"));
    const user = userEvent.setup();
    render(<ChangeEmail currentEmail="old@example.com" />);

    await user.click(screen.getByRole("button", { name: "Change email" }));
    await user.type(screen.getByLabelText("New email address"), "new@example.com{Enter}");

    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.getByLabelText("New email address")).toHaveValue("new@example.com");
  });
});
