import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { ProviderPlanGuide } from "./ProviderPlanGuide";
import { AuthContext } from "../../core/auth/AuthProvider";
import { authFixture } from "../../test/accountFixtures";

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function mount(hasOrganization = true) {
  render(<AuthContext.Provider value={authFixture(hasOrganization ? {} : { selectedOrganization: null })}>
    <MemoryRouter initialEntries={["/getting-started"]}><Routes>
      <Route path="/getting-started" element={<ProviderPlanGuide />} />
      <Route path="/workspaces" element={<p>Workspace list</p>} />
    </Routes></MemoryRouter>
  </AuthContext.Provider>);
}

describe("provider and plan guidance", () => {
  it("shows the seeded plan and makes workspace creation the primary action", async () => {
    const fetcher = vi.fn().mockImplementation((url: string) => {
      const path = new URL(url).pathname;
      const items = path === "/api/development-workspaces" ? [] : path === "/api/providers"
        ? [{ id: "provider_seed", name: "Default provider", providerType: "vultr", enabled: true }]
        : [{ id: "plan_seed", providerAccountId: "provider_seed", name: "Default workspace plan",
            region: "ewr", sku: "vc2-4c-8gb", enabled: true, accountEnabled: true }];
      return Promise.resolve(new Response(JSON.stringify(items), {
        headers: { "content-type": "application/json" },
      }));
    });
    vi.stubGlobal("fetch", fetcher);
    mount();
    expect(await screen.findByRole("heading", { name: "Create your first workspace" })).toBeInTheDocument();
    expect(await screen.findByText("Default provider · Vultr")).toBeInTheDocument();
    expect(screen.getByText("Default workspace plan · ewr · vc2-4c-8gb")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Create workspace" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Add another provider" })).toHaveAttribute("href", "/plans/accounts");
    expect(screen.getByRole("link", { name: "Skip" })).toHaveAttribute("href", "/workspaces");
    expect(fetcher).toHaveBeenCalledTimes(3);
    expect(fetcher.mock.calls.every(([, options]) => options.method === "GET")).toBe(true);
  });

  it("redirects an organization with an existing workspace without starting creation", async () => {
    const fetcher = vi.fn().mockResolvedValue(new Response(JSON.stringify([{ id: "workspace" }]), {
      headers: { "content-type": "application/json" },
    }));
    vi.stubGlobal("fetch", fetcher);
    mount();
    expect(await screen.findByText("Workspace list")).toBeInTheDocument();
    expect(screen.queryByText("Create your first workspace")).not.toBeInTheDocument();
    expect(fetcher).toHaveBeenCalledTimes(1);
    const url = new URL(fetcher.mock.calls[0][0]);
    expect(url.pathname).toBe("/api/development-workspaces");
    expect(url.searchParams.get("organizationId")).toBe("org-1");
    expect(fetcher.mock.calls[0][1].method).toBe("GET");
  });

  it("ignores an older organization's workspace result after switching organizations", async () => {
    let resolveOld!: (response: Response) => void;
    const oldRequest = new Promise<Response>(resolve => { resolveOld = resolve; });
    const fetcher = vi.fn().mockImplementation((url: string) => {
      const target = new URL(url);
      if (target.pathname === "/api/development-workspaces" && target.searchParams.get("organizationId") === "org-1") return oldRequest;
      return Promise.resolve(new Response("[]", { headers: { "content-type": "application/json" } }));
    });
    vi.stubGlobal("fetch", fetcher);
    const page = (organizationId: string) => <AuthContext.Provider value={authFixture({
      selectedOrganization: { id: organizationId, name: "Example", slug: "example", role: "owner" },
    })}><MemoryRouter initialEntries={["/getting-started"]}><Routes>
      <Route path="/getting-started" element={<ProviderPlanGuide />} />
      <Route path="/workspaces" element={<p>Workspace list</p>} />
    </Routes></MemoryRouter></AuthContext.Provider>;
    const { rerender } = render(page("org-1"));
    expect(screen.getByRole("status")).toHaveTextContent("Loading workspaces");
    expect(screen.queryByText("Create your first workspace")).not.toBeInTheDocument();
    rerender(page("org-2"));
    expect(await screen.findByRole("heading", { name: "Create your first workspace" })).toBeInTheDocument();
    await act(async () => resolveOld(new Response('[{"id":"workspace"}]', { headers: { "content-type": "application/json" } })));
    expect(screen.queryByText("Workspace list")).not.toBeInTheDocument();
    expect(fetcher.mock.calls.every(([, options]) => options.method === "GET")).toBe(true);
  });

  it("does not assume an empty organization when the workspace check fails and permits retry", async () => {
    const fetcher = vi.fn().mockRejectedValueOnce(new Error("private diagnostic"))
      .mockImplementation(() => Promise.resolve(new Response("[]", { headers: { "content-type": "application/json" } })));
    vi.stubGlobal("fetch", fetcher);
    mount();
    expect(await screen.findByRole("alert")).toHaveTextContent("Couldn’t load your workspaces.");
    expect(screen.queryByText("Create your first workspace")).not.toBeInTheDocument();
    expect(document.body.textContent).not.toContain("private diagnostic");
    expect(fetcher).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "Retry workspace check" }));
    expect(await screen.findByRole("heading", { name: "Create your first workspace" })).toBeInTheDocument();
    expect(fetcher.mock.calls.every(([, options]) => options.method === "GET")).toBe(true);
  });

  it("keeps unavailable provider reads separate from setup and permits explicit safe read retry", async () => {
    const fetcher = vi.fn().mockImplementation((url: string) => new URL(url).pathname === "/api/providers"
      ? Promise.reject(new Error("private provider diagnostic"))
      : Promise.resolve(new Response("[]", { headers: { "content-type": "application/json" } })));
    vi.stubGlobal("fetch", fetcher);
    mount();
    expect(await screen.findByRole("alert")).toHaveTextContent("Couldn’t load your provider configuration.");
    expect(document.body.textContent).not.toContain("private provider");
    fetcher.mockImplementation(() => Promise.resolve(new Response("[]", { headers: { "content-type": "application/json" } })));
    fireEvent.click(screen.getByRole("button", { name: "Retry provider check" }));
    expect(await screen.findByText("Connect a provider to create a workspace.")).toBeInTheDocument();
    expect(fetcher.mock.calls.every(([, options]) => options.method === "GET")).toBe(true);
  });

  it("does not reinterpret missing organization membership as installation bootstrap", () => {
    const fetcher = vi.fn();
    vi.stubGlobal("fetch", fetcher);
    mount(false);
    expect(screen.getByRole("link", { name: "create one" })).toHaveAttribute("href", "/onboarding");
    expect(screen.queryByRole("link", { name: /setup/ })).not.toBeInTheDocument();
    expect(fetcher).not.toHaveBeenCalled();
  });
});
