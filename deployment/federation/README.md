# Jellyfin with connected servers

Jellyfin 12.4 that can also show and play movies and shows from friends' Jellyfin servers.
**Back up your Jellyfin data before switching.** Coming from an older version, update to the official 12.4 first.
Servers newer than 12.4 must not switch, because their database is not compatible.

## Unraid

1. Docker tab → stop the Jellyfin container and copy its appdata folder.
2. Click the container → **Edit**, and change only **Repository**:

   | Current repository | New repository |
   | --- | --- |
   | `jellyfin/jellyfin` | `ghcr.io/attckdog/jellyfin-federation:latest` |
   | `lscr.io/linuxserver/jellyfin` or `linuxserver/jellyfin` | `ghcr.io/attckdog/jellyfin-federation:linuxserver` |

   Pick the row that matches. The two images store their data differently, so the wrong one looks like an empty server.
3. **Apply**. Paths, ports, variables and GPU settings stay the same.

To go back, set the old repository again with the tag `12.4` (linuxserver: `version-12.4ubu2604`).

## Windows

Download the Windows zip from the [releases](https://github.com/attckdog/jellyfin/releases), extract it and run `Update Jellyfin.cmd`.
It updates an existing official 12.4 installation and saves a backup first.

## Connecting a friend

Your friend creates a regular user (not an administrator) with access to the libraries they want to share.
Enter their address and that login under **Dashboard → Advanced → Connected servers**. Use https over the internet.

The details button of a connected server shows what was synced, what was skipped and why. There you can also
leave out libraries or hide single titles. Videos stay on your friend's server. Only link files, artwork and
subtitles are stored on yours.

If a friend is offline, their titles stay in your library and can be played again once the server is back.

## Making a release

Push the `federation` branches of `jellyfin` and `jellyfin-web`, then push a tag such as `federation-12.4-1` to `jellyfin`.
GitHub Actions builds, tests and publishes the images and the Windows zip. Tags must not start with `v`.
