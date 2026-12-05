# DEEPS

DEEPS is a speedrun practice tracker for managing games, categories, segments,
run splits, strategies, mistakes, history, and statistics.

**Stack:** .NET 8, Blazor WebAssembly, and Tailwind CSS.

**Background photo:** [Sea turtle swimming in deep ocean](https://unsplash.com/photos/a-sea-turtle-swims-in-deep-blue-ocean-water-DxcTHJyVTik)
by Naja Bertolt Jensen, used under the [Unsplash License](https://unsplash.com/license).

## Run locally

Requirements: the .NET 8 SDK and Node.js.

```bash
npm ci
dotnet run
```

The app prints its local URL when it starts. Tailwind CSS is rebuilt during
`dotnet build` when `node_modules` is present. To rebuild it manually:

```bash
npm run build:css
```

For live CSS updates while developing, run `npm run watch:css` in another
terminal.

## Supabase setup

DEEPS uses Supabase Auth for accounts and stores profiles and game progress in
Supabase. Local storage remains the browser cache.

1. Create a Supabase project and enable email sign-ups under
   **Authentication → Providers → Email**. Choose whether email confirmation
   is required.
2. Set the Auth **Site URL** to your app’s origin. Add deployed origins to the
   redirect allow list when using confirmation links or OAuth.
3. Configure `wwwroot/appsettings.json` with the project URL and public
   anon/publishable key:

   ```json
   {
     "Supabase": {
       "Url": "https://YOUR-PROJECT-REF.supabase.co",
       "AnonKey": "YOUR_PUBLIC_ANON_OR_PUBLISHABLE_KEY"
     }
   }
   ```

   This configuration is delivered to the browser. The URL and anon/publishable
   key are public; never put a `service_role` or secret key in this file. Ensure
   the file is available before publishing, either from the repository or your
   deployment configuration. The checked-in configuration targets the
   maintainer's Supabase project; registrations from that build go to that
   project. Replace it with your own project's public settings if you do not
   intend to use the maintainer's project. Review that project's email
   confirmation and authentication rate-limit settings before public use.
4. Apply the database migrations in timestamp order. For a new project, apply
   all four. The currently configured project already has the base schema, so
   apply only migrations that are still pending. Never run an applied migration
   again.
5. In Supabase, check **Table Editor** for the `public` tables and **Database →
   Schema Visualizer** for their relationships.
6. Run DEEPS, register or sign in on the Account screen, then add a game and
   progress. Existing local progress is merged on first sign-in; subsequent
   game-data changes sync to the signed-in user.

### Database migrations

- [`20261204150000_accounts_and_speedrun_progress.sql`](supabase/migrations/20261204150000_accounts_and_speedrun_progress.sql)
  creates profiles, the public read-only game catalog, and user-owned progress
  tables. The catalog includes Bookworm Adventures; it does not supply game
  categories or split points.
- [`20261205010000_profiles_avatar_and_progress_sync.sql`](supabase/migrations/20261205010000_profiles_avatar_and_progress_sync.sql)
  adds profile pictures, the avatar bucket and policies, ordering fields, and
  the transactional progress-sync function.
- [`20261205020500_support_repeated_segment_splits.sql`](supabase/migrations/20261205020500_support_repeated_segment_splits.sql)
  allows ordered repeated splits for segment-loop runs.
- [`20261205160700_remove_public_avatar_listing.sql`](supabase/migrations/20261205160700_remove_public_avatar_listing.sql)
  removes the policy that allowed anonymous users to list avatar objects.

Progress tables use Row Level Security to restrict access to each account’s
data. Avatar images in the public bucket remain retrievable by their public
URLs, but users cannot list the bucket; only the owning account can upload,
update, or delete files in its folder. Do not store private images in that
bucket. Browser sessions are kept in local storage, so production deployments
should use HTTPS and protect the app against cross-site scripting.

## Windows global hotkeys

On Windows, `dotnet run` builds and starts the hotkey helper as a hidden
background process alongside the app. It remains active while the app process
runs and exits when that process closes. The helper uses a system-wide
low-level keyboard hook, so it observes keystrokes while active, but forwards
only configured timer keys over loopback and does not suppress them; the game
also receives those key presses. Some games' anti-cheat systems may flag
keyboard hooks. Choose bindings that do not conflict with in-game actions.

The helper currently supports Windows and the locally hosted HTTP app; deployed
HTTPS sites cannot connect to its local WebSocket. To run the helper separately
for troubleshooting:

```bash
dotnet run --project Deeps.Hotkeys
```

## Features

- Manage games, categories, segments, goals, and strategies.
- Practice with a timer, splits, comparisons, notes, pause/resume, undo/skip,
  countdown, segment-loop mode, keyboard controls, and gamepad controls.
- Save data in browser local storage and sync game progress when signed in.
- Review run history, personal-best progression, and segment statistics.
- Import and export JSON, CSV, and LiveSplit `.lss` data.
- Configure hotkeys, gamepad buttons, timing method, and timer display.
- Use dark and light themes.
- Open a live overlay in another tab in the same browser profile.

## Overlay and OBS

Open a category’s Practice page and choose **OBS Overlay**. The Practice page
and overlay communicate through `BroadcastChannel`, so they must be open in the
same browser profile. OBS Browser Source uses a separate browser context and
may not receive those updates; OBS integration has not been tested. Window
Capture of the browser is an alternative.

## Tests

Run the unit tests with:

```bash
dotnet test Deeps.sln
```

Tests cover statistics, goal-time parsing, local game progress persistence,
Supabase request mapping, and auth token refresh. Sign-up, avatar upload, and
authenticated live database sync still require manual verification. The
Supabase SQL migrations, Windows keyboard hook, and browser overlay do not
currently have automated tests.

## Deployment checklist

- Publish with `dotnet publish Deeps.csproj -c Release`.
- Host the published `wwwroot` files with HTTPS and a fallback to `index.html`
  for client-side routes.
- Make sure `wwwroot/appsettings.json` contains the production project URL and
  anon/publishable key before publishing.
- Apply all pending migrations and configure the Supabase Auth Site URL and
  redirect allow list for the deployed origin.
- Treat the Windows hotkey helper as a local-development feature; it is not
  available to a remote HTTPS deployment.
