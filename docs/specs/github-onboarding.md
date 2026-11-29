# Spec: GitHub connection in first-run onboarding

Status: Proposed
Tracking: muniperez/municode#246; implementation: muniperez/municode#247

## Problem

First-run onboarding currently creates an organization and immediately sends the
user to `/workspaces`. Connecting GitHub is a separate, organization-scoped
operation in **Settings → GitHub**. That page explains GitHub App registration
and installation, asks for the owner and account type, and handles repository
verification and recovery. Users must discover and complete that setup later,
outside the onboarding path.

GitHub access is useful when starting work, but setup depends on GitHub and may
require organization-owner approval. Onboarding should introduce it at the
right time without making a third-party integration a prerequisite for using
Municode.

## Goals

- Include GitHub connection as a clear step in the first-run onboarding flow,
  immediately after organization creation.
- Reuse the existing user-owned GitHub App registration, installation,
  repository selection, verification, and recovery behavior.
- Return to the onboarding flow after GitHub redirects back to Municode, with
  the created organization and current step restored.
- Make GitHub optional: users can skip it, enter the workspace dashboard, and
  connect it later from **Settings → GitHub**.
- Keep onboarding status and next actions concise; preserve necessary
  permission, repository-scope, and recovery information.

## Non-goals

- Automatically creating a GitHub App, installing it, or granting repository
  access on the user's behalf.
- Making GitHub required to create an organization or use the dashboard.
- Replacing or removing **Settings → GitHub**.
- Using this integration as workspace Git credentials or enabling automatic
  clone, push, or pull-request authentication.
- Changing GitHub App permissions, authorization policy, or the existing
  backend connection state machine.
- Adding provider setup or workspace creation to this onboarding change.

## User experience

1. A new authenticated user creates an organization as today.
2. On success, onboarding advances to **Connect GitHub** for that organization.
   Explain briefly that connecting GitHub lets Municode access only the
   repositories the user selects, and that setup uses the user's own GitHub App.
3. Offer **Set up GitHub** and **Skip for now**. The user can also continue
   without connecting GitHub if registration, installation, or organization
   approval is not available yet.
4. **Set up GitHub** starts the existing organization-scoped App flow. Preserve
   the personal-account/organization choice and the existing GitHub-side
   repository selection. Do not create a second onboarding-only integration
   path.
5. After GitHub redirects to Municode, return to the onboarding GitHub step for
   the same organization. Show a concise connected state only after the
   existing callback and repository verification complete. Then offer
   **Continue to workspaces**.
6. If the flow is canceled, expires, remains pending, or fails, return to the
   same step with one clear recovery action and **Skip for now**. Do not
   resubmit a stale GitHub manifest or imply that an App or installation
   succeeded when it was not verified.
7. If the organization is already connected when the step loads, show the
   verified state and do not start a duplicate setup.
8. Skipping or finishing onboarding navigates to `/workspaces`. GitHub remains
   available later in **Settings → GitHub**.

## Behavior and safety

- The organization creator must be authorized to configure its GitHub
  connection. Continue to enforce the existing owner/admin checks on the
  server; hiding setup controls is not authorization.
- Preserve the existing GitHub App permission explanation and the
  `Only select repositories` choice. Display the verified repository scope
  when available.
- Callback continuation must be a fixed, same-origin onboarding destination
  tied to the callback's verified organization. Do not accept an arbitrary
  return URL or trust an organization ID from the browser without checking
  membership and authorization.
- Keep setup state and credentials out of URLs, browser storage, logs, and issue
  text. Reuse the server-issued callback state and existing one-use behavior.
- On recovery, distinguish a pending App registration from a completed App so
  the user is not directed to create a duplicate.
- Keep screen-reader status announcements, keyboard access, and visible step
  progress for the wizard.

## Scope

- Evolve the current organization-creation screen into a small first-run
  wizard with an organization step and a GitHub connection step.
- Add a safe continuation from the existing GitHub callback/installed routes
  back into onboarding; retain their current Settings return behavior for
  non-onboarding setup.
- Reuse existing GitHub setup/status operations and keep Settings usable as the
  later entry point.
- Add focused tests for the onboarding sequence, skip and resume behavior,
  connected/pending/failure states, authorization, and callback continuation.
- Update user-facing dashboard documentation if the onboarding entry point
  changes the documented first-run flow.

## Acceptance criteria

- A new user still creates an organization before GitHub setup begins.
- Successful organization creation advances to a distinct GitHub onboarding
  step rather than immediately navigating to `/workspaces`.
- The GitHub step clearly explains the user-owned App and selected-repository
  access, and has both **Set up GitHub** and **Skip for now** actions.
- Skipping GitHub reaches `/workspaces` without blocking the account or
  organization.
- A GitHub callback initiated from onboarding returns to the same authorized
  organization and onboarding step; existing Settings-originated callbacks
  retain their Settings return path.
- Only a server-verified connected state is presented as connected. Pending,
  canceled, expired, failed, and already-connected states have distinct,
  actionable outcomes and never create duplicate Apps or replay credentials.
- The user can resume or complete onboarding after reload or the external
  GitHub redirect without losing the organization context.
- Users who have already completed onboarding continue to be routed to
  `/workspaces`; later GitHub setup remains available in Settings.
- Focused dashboard tests cover wizard navigation, skip, callback return,
  success, failure/recovery, and existing-user behavior; dashboard typecheck
  passes.

## Related work

- #79 improved GitHub App setup and installation confirmation; it is closed
  and does not add GitHub to onboarding.
- #242 simplifies provider, plan, and GitHub administration states. This
  feature reuses those GitHub setup behaviors but owns the first-run wizard and
  callback continuation.
- #241 simplifies account/setup/recovery copy. This spec is limited to the
  organization-to-GitHub onboarding sequence.

**Effort / complexity:** Medium. One dashboard flow plus callback continuation,
with careful handling of organization context, existing integration state, and
GitHub redirect/recovery behavior. No backend state-machine or permission
changes are intended.
