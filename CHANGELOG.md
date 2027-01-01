# Changelog

All notable changes to Compose Wellness. Versions follow [Semantic Versioning](https://semver.org/).

## 1.5.1 - 2027-01-01

- Show total space reclaimed by automatic cleanup between Recreated and Duration in each
  update summary. A dash indicates a skipped run or an incomplete total.

## 1.5.0 - 2027-01-01

- Add read-only System Information in Settings, including host and Docker versions, active
  configuration and a persisted summary of the last automatic cleanup.
- Align Host disk with Update All and let users hide the indicator without disabling checks.
  Existing installations keep the indicator visible.

## 1.4.0 - 2026-12-31

- In Settings → About, Check for updates becomes Update now when a release is available.
- Save Allow self-update to enable or disable installation from the dashboard. Host restrictions
  still apply. Release checks continue when installation is disabled.

## 1.3.1 - 2026-12-31

- Move the automatic cleanup switch from the dashboard to the top of the Automatic cleanup
  section in Settings. Use Save settings to apply changes.
- Upgrade CI and release workflows to GitHub Actions that run on Node.js 24.

## 1.3.0 - 2026-12-31

- Add a Settings panel for stack updates, theme, cleanup, disk alerts, logging and release checks.
- Add Clean up now with a host-wide confirmation, live progress and a separate cleanup result.
- Preserve the automatic cleanup choice from v1.2.1. Manual cleanup works independently.

## 1.2.1 - 2026-12-30

- Turn automatic Docker cleanup on or off from the dashboard. The choice takes effect
  without restarting the service and survives upgrades. Enabling requires confirmation.

## 1.2.0 - 2026-12-30

- Show host disk usage on the dashboard and check available space before updates.
  Warn at 80% and flag critical usage at 90% by default.
- Add optional host-wide cleanup of dangling Docker images and build cache after
  successful runs. Set ComposeWellness__AutoCleanup=true to enable the seven-day filter.
- Keep live logs and updates running when writing or closing a disk log fails.

## 1.1.9 - 2026-10-19

- Fix: the age of the last release check is measured on the monotonic clock. A wall clock that
  jumped backwards (for example an NTP correction after a reboot) made the last check look fresh
  for hours, so a new release did not show up when the page was opened.
- Every failed release check is logged as a warning, not only the first of a kind, and
  `GET /api/settings` reports the reason as `updateCheckError`.

## 1.1.8 - 2026-10-19

- Hovering a folder under "Detected stack folders" shows an update icon that updates only that
  folder. The icon overlaps the neighbouring chip instead of moving the list.
- `POST /api/update?stack=<folder name>` runs the update for one stack folder. The name is only
  matched against discovered folders and is never used as a path; unknown names return `404`.

## 1.1.7 - 2026-09-17

- The update notice is a full-width banner above the title bar, matching its width and padding,
  with an accent line along the bottom edge.

## 1.1.6 - 2026-09-17

- Wording: the panel is now "Detected stack folders" and the result table column "Stack folder",
  since every folder below the root is listed and a skipped folder is not necessarily a stack.

## 1.1.5 - 2026-09-17

- The update notice moved from above the footer to the very top of the page, above the title bar.
- New "Ignore this version" link in the notice. It hides the notice in that browser until a newer
  release exists; stored in the browser, not on the server.

## 1.1.4 - 2026-09-17

- Two icon buttons next to "Follow output": copy the console text to the clipboard, and clear
  the console on this page (the server log is untouched and replayed on reload).

## 1.1.3 - 2026-09-16

- Opening the page more than 10 minutes after the previous release check starts a new check, so
  a release published minutes ago shows up right away instead of after the 6 hour timer.
  `GET /api/settings` reports `checking` while that check runs.

## 1.1.2 - 2026-09-16

- The live console shows one line per image layer during `docker compose pull`, overwritten as
  the download progresses, instead of a new line for every progress step. Log files are unchanged.

## 1.1.1 - 2026-09-15

- Maintenance release used to exercise the new self-update button. No functional changes.

## 1.1.0 - 2026-09-15

- The page checks GitHub for a newer release and shows the available version above the footer (moved to the top of the page in 1.1.5).
- **Update Compose Wellness** button: a root-owned systemd path unit installed
  by `install.sh` downloads the latest release and runs its `install.sh`. No console needed.
  Configurable with `ALLOW_SELF_UPDATE` (default true) and `UPDATE_REPOSITORY` (default
  `martingertsen/compose-wellness`, empty disables the check). Upgrading from 1.0.0 needs one
  manual `install.sh` run to install the helper units.
- `ComposeWellness --version` prints the version.
- Releases include a `SHA256SUMS` file; the self-update verifies the download against it.
- `GET /api/settings` reports `latestVersion`, `releaseUrl`, `updateAvailable`, `canSelfUpdate`
  and `updateRepository`. New `POST /api/self-update`.

## 1.0.0 - 2026-09-15

First public release.

- One button, **Update All**, updates every Docker Compose stack found directly below a
  configurable root directory. Discovery is dynamic and never recursive.
- An `update.sh` in a stack directory takes over the update of that stack.
- Standard stacks run `docker compose pull` and `docker compose up -d`; `--remove-orphans` is
  optional (`RemoveOrphans`, off by default). Completely stopped stacks are skipped.
- The result of every stack shows whether containers were actually recreated, detected by
  comparing container ids before and after the update.
- Live console output in the browser over Server-Sent Events, with reconnect and replay. Stack
  headings show progress, for example `=== backend === [3 of 19]`.
- One failing stack never stops the others. Only one update runs at a time, enforced on the server.
- Detected stacks are listed on the page with a refresh button. The scanned folder is shown in the
  top bar and can optionally be changed there (`AllowRootDirectoryChange`, off by default); the
  choice is persisted in `settings.json`.
- Dark mode follows the browser, with a toggle for the current browser session. The application
  version is shown in the page footer and returned by `GET /api/settings`.
- Runs directly on the Linux host as a systemd service, so it can recreate every container
  including management tools. Self-contained releases for linux-x64 and linux-arm64 are built by
  GitHub Actions; `install.sh` installs and upgrades in place and keeps existing settings.
- Security: binds to localhost by default, CSRF guard on state-changing requests, no paths or
  commands accepted from the browser, executables started without a shell.
- Optional per-update log files on disk with retention. No automatic image pruning.
