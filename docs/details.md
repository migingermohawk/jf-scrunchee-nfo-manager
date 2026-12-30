# NFO Manager in detail

The longer version of the [README](../README.md): what's on each page, when things run, and how it treats your files.

## Where it fits

![Scrunchee on phone, TV and PC, your server at home with Jellyfin, both plugins, Seerr and Scrob, and the internet](overview.png)

Solid means needed, dotted means optional.

## The pages

| Area | What it does |
|---|---|
| **Overview** | What is running now, with Jellyfin's progress bar and a Stop button, and the recent runs and newly added items processed. |
| **Tags** | Map a folder to one or more tags, then add or remove those tags on every item under it (movies, series, seasons, episodes, music, books, videos).  Movie, series and episode NFO files are updated too. |
| **Enrichment** | Fill missing fields in movie and series NFOs from TMDB (studio, genres, plot, outline, tagline, rating, premiere date, status, content rating, original title, cast, collection, country), or replace them with *Overwrite*.  Can also add each title's TMDB keywords as tags (add-only; never removes a tag). |
| **Artwork** | Pull a fresh poster, fanart or season poster from TMDB, and shrink image files toward their target size using Jellyfin's own image encoder: one target for posters and other tall pictures, one for fanart and other wide ones.  Anything just pulled is resized in the same pass.  Only movies, shows, seasons and episodes are touched; home videos and photos libraries are left alone.  Posters stay at least 1000 px wide and fanart 1920 px; a picture that can't reach the target that way is left as it is. |
| **NFO inspector** | Read any movie, series or episode NFO as it is on disk, edit it, and save it.  The text is checked as valid XML before anything is written, and it is saved only to the file that was read. |
| **Settings** | The TMDB API key (write-only, with a test), processing newly added items automatically after a delay you choose, and a *Danger zone* that removes one tag from every item on the server. |
| **About** | The installed version, what the plugin does, and links to its source code and to the Scrunchee app and Scrunchee Sync. |

Tags, enrichment and artwork run from a saved folder mapping: with *Run now*, on a Jellyfin *Scheduled Tasks* trigger, or for newly added items.  Enrichment and artwork can also run once on one title (*One title*: pick its folder and go; nothing is saved).  Nothing runs on its own unless you set it up.

A scheduled run skips titles that haven't changed since they were last done: enrichment when the title's NFO is as it was left, artwork fetching when the same kinds were fetched and the files are still there.  Every title is done again after 30 days, so changes on TMDB still arrive.  *Run now* and *One title* always do every title.

Details and posters follow the server's metadata language (Dashboard > General, or the library's own setting): text comes in that language, with English where TMDB has no translation; posters prefer that language, then English, then the title's original language, then textless; fanart stays textless first.  The age rating is the one for the server's country, or the US one when there is none.

## Why patch the NFO file directly?

Jellyfin's "Save metadata to nfo files" only writes during a metadata **refresh**, which a tag edit or a library scan does not guarantee, and when it does write it rewrites the whole NFO from its own state.  This plugin changes only the elements it is asked to (for example the `<tag>` elements) in NFO files that already exist, using the names Jellyfin and Kodi use (`movie.nfo`, `tvshow.nfo`, `<episode>.nfo`).  It never creates an NFO from nothing.

## Set up

- **TMDB API key** (Enrichment and Artwork only): get a free v3 API key from [themoviedb.org](https://www.themoviedb.org/settings/api) and enter it on the Enrichment tab.  It is kept in the plugin's configuration on your server and only sent to TMDB.
- **Folders**: the folder picker starts at the folder your libraries share (for example `/media`) and only offers library folders.  Every path the plugin reads or writes must be inside one of your libraries.

## Be careful with

- **Changes are written to your files.**  Tagging, Enrichment and the NFO Inspector edit NFO files; Artwork overwrites and re-encodes image files in place.  There is no undo, so try a mapping on a small folder first, and keep backups.  Each file is written to a temporary file first and then swapped in, so the new file belongs to the user Jellyfin runs as: fine when Jellyfin and Sonarr/Radarr run as the same user (the usual Docker PUID setup).
- **Remove a tag everywhere** affects the whole server, not one folder.
- Tags change in Jellyfin straight away.  Changes made only to files (enriched NFO fields, new artwork) show in Jellyfin after its next refresh of those items; newly added items processed automatically are refreshed right away.
