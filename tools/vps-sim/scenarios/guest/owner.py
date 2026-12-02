# SPDX-License-Identifier: MPL-2.0
"""Runner-side first-owner bootstrap for a seeded Municode control plane (vps-sim only).

`bootstrap` completes first-owner setup headlessly, then approves a CLI login session that a
real `municode login --no-browser` started on the same runner. API sequence (all HTTPS with
system trust, which `test-ca-trust` extends with the run's test root):

1. `GET  /api/account/setup` -> `{state}`; `required` means a setup token is still unused.
2. `POST /api/account/setup` with `Origin: <dashboard>` and no Authorization, body exactly
   `{setupToken, email, password, displayName, organizationName, organizationSlug}`. The setup
   token is read from stdin; Kratos password sign-in is enabled alongside passkeys, so no
   WebAuthn ceremony is needed.
3. `GET  /api/account/flows/login/browser?returnTo=/workspaces` -> Kratos flow with `csrf_token`
   (sets flow cookies).
4. `POST /api/account/flows/login?flow=<id>` with `Origin`, body
   `{csrf_token, method: "password", identifier, password}` -> `session.csrfToken` and session cookies.
5. `GET  /api/me` -> the single owned organization.
6. `POST /api/cli-login-sessions/<id>/approve` with cookies, `Origin` and `X-Municode-CSRF`,
   body `{organizationId}`. The CLI then exchanges the approved session for its token.
7. `POST /api/api-keys` with the dashboard session creates a short-lived-run scoped credential.
   The one-time token is written to a 0600 file and never printed.

The generated password stays in `--secret-dir` (0700/0600) and is never printed. stdout
carries one JSON object of non-secret identifiers.
"""

import argparse
import http.cookiejar
import json
import os
import re
import secrets
import stat
import sys
import urllib.error
import urllib.parse
import urllib.request

CSRF_HEADER = "X-Municode-CSRF"
SESSION_ID = re.compile(r"[A-Za-z0-9_-]{1,128}")
WORKSPACE_LIFECYCLE_SCOPES = [
    "providers:read", "providers:write", "plans:read", "plans:write",
    "workspaces:read", "workspaces:write",
]


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_args, **_kwargs):
        return None


class Client:
    def __init__(self, api, console, opener=None):
        self.api, self.console = api.rstrip("/"), console.rstrip("/")
        self.jar = http.cookiejar.CookieJar()
        self.opener = opener or urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar), NoRedirect())
        self.csrf = None

    def call(self, method, path, body=None, *, origin=True, expect=(200,)):
        headers = {"Accept": "application/json"}
        data = None
        if body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        if origin:
            headers["Origin"] = self.console
        if self.csrf and method != "GET":
            headers[CSRF_HEADER] = self.csrf
        request = urllib.request.Request(self.api + path, data=data, method=method, headers=headers)
        try:
            with self.opener.open(request, timeout=60) as response:
                status, raw = response.status, response.read(1 << 20)
        except urllib.error.HTTPError as error:
            status, raw = error.code, error.read(1 << 16)
        if status not in expect:
            code = ""
            try:
                parsed = json.loads(raw)
                code = parsed.get("code") or (parsed.get("error") or {}).get("code", "")
            except (ValueError, AttributeError):
                pass
            raise SystemExit("{} {} returned HTTP {} {}".format(method, path.split("?")[0], status, code).strip())
        return json.loads(raw) if raw.strip() else {}


def secret_file(directory, name, factory):
    path = os.path.join(directory, name)
    if not os.path.exists(path):
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as handle:
            handle.write(factory())
    with open(path) as handle:
        return handle.read().strip()


def login(client, email, password):
    flow = client.call("GET", "/api/account/flows/login/browser?returnTo=%2Fworkspaces", origin=False)["flow"]
    csrf = next(n["value"] for n in flow["ui"]["nodes"] if n.get("name") == "csrf_token")
    result = client.call("POST", "/api/account/flows/login?flow=" + urllib.parse.quote(flow["id"], safe=""),
                         {"csrf_token": csrf, "method": "password", "identifier": email, "password": password})
    if not (result.get("session") or {}).get("csrfToken"):
        raise SystemExit("password sign-in did not return a session")
    client.csrf = result["session"]["csrfToken"]


def owned_organization(client):
    owned = [o for o in client.call("GET", "/api/me", origin=False).get("organizations", []) if o.get("role") == "owner"]
    if len(owned) != 1:
        raise SystemExit("expected exactly one owned organization")
    return owned[0]["id"]


def authenticated_client(args):
    path = os.path.join(args.secret_dir, "owner-password")
    try:
        fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
        with os.fdopen(fd, "r", encoding="utf-8") as handle:
            info = os.fstat(handle.fileno())
            if not stat.S_ISREG(info.st_mode) or info.st_mode & 0o077 or info.st_uid != os.getuid():
                raise SystemExit("owner password file is not private")
            password = handle.read().strip()
    except OSError:
        raise SystemExit("owner password file is unavailable")
    if not password:
        raise SystemExit("owner password file is empty")
    client = Client(args.api, args.console)
    login(client, args.email, password)
    return client


def create_marker(args):
    if not re.fullmatch(r"vps-sim-(before|after)-[a-f0-9]{16}", args.slug or ""):
        raise SystemExit("invalid simulator marker slug")
    if not args.name or len(args.name) > 100:
        raise SystemExit("invalid simulator marker name")
    client = authenticated_client(args)
    marker = client.call("POST", "/api/organizations", {
        "name": args.name, "slug": args.slug}, expect=(201,))
    if marker.get("slug") != args.slug or not isinstance(marker.get("id"), str):
        raise SystemExit("API did not create the requested simulator marker")
    print(json.dumps({"id": marker["id"], "slug": marker["slug"]}))


def check_marker(args):
    if not re.fullmatch(r"vps-sim-(before|after)-[a-f0-9]{16}", args.slug or ""):
        raise SystemExit("invalid simulator marker slug")
    client = authenticated_client(args)
    organizations = client.call("GET", "/api/organizations", origin=False)
    if not isinstance(organizations, list):
        raise SystemExit("API returned an invalid organization list")
    matches = [item for item in organizations if isinstance(item, dict) and item.get("slug") == args.slug]
    if len(matches) > 1:
        raise SystemExit("API returned duplicate simulator markers")
    print(json.dumps({"present": bool(matches), "slug": args.slug}))


def bootstrap(args, stdin=None, client=None):
    stdin = stdin or sys.stdin
    if not SESSION_ID.fullmatch(args.cli_session or ""):
        raise SystemExit("--cli-session must be the CLI login session ID")
    os.makedirs(args.secret_dir, mode=0o700, exist_ok=True)
    os.chmod(args.secret_dir, 0o700)
    client = client or Client(args.api, args.console)
    password = secret_file(args.secret_dir, "owner-password", lambda: secrets.token_urlsafe(24))
    capabilities = client.call("GET", "/api/account/capabilities", origin=False)
    status = client.call("GET", "/api/account/setup", origin=False)
    if status.get("state") == "required":
        setup_token = stdin.read().strip()
        if not setup_token:
            raise SystemExit("setup token missing on stdin")
        client.call("POST", "/api/account/setup", {
            "setupToken": setup_token, "email": args.email, "password": password, "displayName": "vps-sim owner",
            "organizationName": args.org_name, "organizationSlug": args.org_slug})
    after = client.call("GET", "/api/account/setup", origin=False)
    login(client, args.email, password)
    organization = owned_organization(client)
    approved = client.call("POST", "/api/cli-login-sessions/{}/approve".format(args.cli_session),
                           {"organizationId": organization})
    key = client.call("POST", "/api/api-keys", {
        "organizationId": organization, "name": "vps-sim workspace lifecycle",
        "scopes": WORKSPACE_LIFECYCLE_SCOPES,
    }, expect=(201,))
    token = key.get("token")
    if not token:
        raise SystemExit("scoped workspace API key was not returned")
    token_path = os.path.join(args.secret_dir, "workspace-lifecycle.token")
    fd = os.open(token_path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, "w") as handle:
        handle.write(token + "\n")
    print(json.dumps({"organizationId": organization, "setupBefore": status.get("state"),
                      "setupAfter": after.get("state"), "approval": approved.get("status"),
                      "scopes": approved.get("scopes"),
                      "workspaceApiKeyScopes": WORKSPACE_LIFECYCLE_SCOPES,
                      "signInMethods": sorted(k for k in ("password", "passkey") if capabilities.get(k) is True)}))


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["bootstrap", "create-marker", "check-marker"])
    parser.add_argument("--api", required=True)
    parser.add_argument("--console", required=True)
    parser.add_argument("--email", required=True)
    parser.add_argument("--org-name", default="vps-sim")
    parser.add_argument("--org-slug", default="vps-sim")
    parser.add_argument("--secret-dir", required=True)
    parser.add_argument("--cli-session")
    parser.add_argument("--name")
    parser.add_argument("--slug")
    args = parser.parse_args(argv)
    if args.command == "bootstrap":
        bootstrap(args)
    elif args.command == "create-marker":
        if not args.name or not args.slug:
            parser.error("create-marker requires --name and --slug")
        create_marker(args)
    elif args.command == "check-marker":
        if not args.slug:
            parser.error("check-marker requires --slug")
        check_marker(args)


if __name__ == "__main__":
    main()
