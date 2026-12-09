# Spec: Account recovery codes without email

Status: Implemented
Tracking: muniperez/municode#390

## Problem

Municode installations usually run without SMTP, so Kratos email recovery is
disabled. A user who forgets their password, including the first owner, has no
self-service way back in. Kratos `lookup_secret` codes are a second factor and
cannot reset a password.

## Behavior

- **Setup.** Browser setup at `/setup` returns a one-time recovery code with the
  completion result. The page signs the owner in, then shows the code with
  **Copy** and **Download** actions. **Continue** stays disabled until the owner
  checks **I saved my recovery code**. Host-side completion issues no code.
- **Format.** 20 Crockford base32 characters, shown as
  `XXXXX-XXXXX-XXXXX-XXXXX` (100 bits). Input ignores case, spaces and
  dashes, and reads `O` as `0` and `I`/`L` as `1`.
- **Storage.** Only the SHA-256 hash and creation time are stored on the user
  (`recovery_code_hash`, `recovery_code_created_at`). The code is never logged.
- **Reset.** `/recover` (linked as **Forgot password?** from sign-in when email
  recovery is off) takes email, recovery code and a new password (8–1024
  characters). On success Municode:
  1. atomically replaces the stored hash, so a code works once;
  2. revokes the user's browser and identity-provider sessions;
  3. sets the new password;
  4. returns a replacement code, which the page shows with the same save gate.

  If the identity provider fails, the original code stays valid. Unknown
  email, wrong code and malformed code all return `recovery_code_invalid`.
  API keys are not revoked.
- **Settings.** **Settings → Account → Recovery code** shows whether a code is
  set and when. **Generate new code** replaces it and requires a sign-in within
  the last 15 minutes; otherwise the page asks the user to confirm it's them
  first.

## API

| Method | Path | Auth | Result |
| --- | --- | --- | --- |
| `GET` | `/api/account/recovery-code` | Browser session | `{ configured, createdAt }` |
| `POST` | `/api/account/recovery-code` | Browser session signed in ≤15 min ago | `{ recoveryCode }`, or 403 `reauthentication_required` |
| `POST` | `/api/account/recovery-code/redeem` | Anonymous | `{ recoveryCode }` |

`redeem` follows the setup endpoint's transport rules: HTTPS only, `Origin`
must equal the dashboard origin, JSON body of exactly `email`, `recoveryCode`
and `password` up to 8 KB, `Cache-Control: no-store`, and an installation-wide
limit of 10 attempts per minute (`recovery_rate_limited`).

## Acceptance

- Setup shows a code once and only stores its hash.
- A code resets the password once, signs out other sessions, and yields a new
  code; reuse fails.
- A failed identity update keeps the old code usable.
- Regeneration requires a fresh sign-in and invalidates the previous code.
