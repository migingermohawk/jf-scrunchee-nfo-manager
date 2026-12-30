# Scrunchee NFO Manager

[![Version](https://img.shields.io/github/v/release/migingermohawk/jf-scrunchee-nfo-manager?label=version&color=6d3b7a)](https://github.com/migingermohawk/jf-scrunchee-nfo-manager/releases)
![C# on .NET 9](https://img.shields.io/badge/C%23-.NET_9-512BD4?logo=dotnet&logoColor=white)
[![Jellyfin 10.11](https://img.shields.io/badge/Jellyfin-10.11-00A4DC?logo=jellyfin&logoColor=white)](#install)
[![Licence: GPL-3.0](https://img.shields.io/badge/licence-GPL--3.0-blue)](LICENSE)

A Jellyfin plugin that keeps your library tidy: tags, missing details and artwork.

![The Tags page, and the Overview on a phone with a run in progress](docs/tags.png)

## Why it exists

It started as a small tool for one boring job: tagging everything in a folder, without opening every film one by one.  Then I wanted the missing details filled in, and my posters brought down to a sensible size, so it grew.

It works on the NFO files as well as Jellyfin itself.  Those are the little text files that sit next to your films and hold their details.  Keeping them right means your tags and details are still there if you ever rebuild your library or move it somewhere else.

## What it does

- **Tags**: pick a folder, pick some tags, and everything inside gets them.  You can take them off the same way
- **Missing details**: fills gaps from TMDB, like the plot, genres, cast, studio and age rating
- **Artwork**: gets posters and backgrounds from TMDB, and shrinks pictures that are bigger than they need to be
- **Look inside an NFO file**: read it, edit it and save it.  It checks the file is valid first
- **Runs when you want**: press Run now, put it on a schedule, or have it sort out new films and shows as they arrive
- **One title**: fix just the one, without setting anything up

Nothing runs until you set it up.

## Install

You need Jellyfin **10.11**.  It doesn't work with Jellyfin 12 yet, but [that's coming](#whats-coming).

1. In Jellyfin: **Dashboard → Plugins → Repositories → Add**.
2. Name: `Scrunchee NFO Manager`.  URL:
   ```
   https://raw.githubusercontent.com/migingermohawk/jf-scrunchee-nfo-manager/main/manifest.json
   ```
3. **Dashboard → Plugins → Catalog**: install *Scrunchee NFO Manager* and restart Jellyfin.

Updates then appear in Jellyfin's Plugins page like any other plugin.

**Manually**: download the zip from a [release](https://github.com/migingermohawk/jf-scrunchee-nfo-manager/releases), unzip it into a new folder under Jellyfin's `plugins` folder, and restart Jellyfin.

For missing details and artwork you'll need a free TMDB key from [themoviedb.org](https://www.themoviedb.org/settings/api).  It goes in the plugin's Settings.  Tags work without one.

## Be careful

- **This changes your files.**  It edits NFO files and replaces pictures, and there's no undo.  Try it on a small folder first, and keep a backup.
- **"Remove a tag everywhere" means everywhere**, on the whole server, not just one folder.
- **It needs NFO files to be there already.**  It updates them but doesn't create them.  If you don't have any, turn on the Nfo metadata saver for your library in Jellyfin and refresh it first.
- It only touches films and shows for details and artwork.  Your home videos and photos are left alone.

## What's coming

- **Jellyfin 12 support.**  For now, stay on 10.11 if you want to use this.
- **A standalone Docker app.**  It will do the job of both plugins, Scrunchee Sync and NFO Manager, in one place next to your server instead of inside Jellyfin.

## What's Scrunchee?

[Scrunchee](https://github.com/migingermohawk/scrunchee) is a Jellyfin app for Android phones, Android TV, Windows and Linux, cloned from [Plezy](https://github.com/edde746/plezy) and built on from there.  You use it to watch what's on your Jellyfin server, find and request new things, and see what your friends are watching.

I made both for myself and my family.  They're built around a local setup: your own Jellyfin server at home.

## Do you need the app?

No.  This works on its own with any Jellyfin server, whatever app you watch on.  In Jellyfin itself they're normal tags, so you can filter by them.

If you do use the Scrunchee app, it can do more with them: show a badge on the poster for a tag, or turn a tag into a row on Home.  That happens in the app, not in Jellyfin.  You choose which tags get a badge in the app's settings, or once for everyone with [Scrunchee Sync](https://github.com/migingermohawk/jf-scrunchee-sync).

## Docs

- [NFO Manager in detail](docs/details.md): every page, when things run, and how it treats your files
- [Scrunchee](https://github.com/migingermohawk/scrunchee): the app
- [Scrunchee's feature list](https://github.com/migingermohawk/scrunchee/blob/main/docs/features.md): what the app can do, tag badges included
- [Scrunchee Sync](https://github.com/migingermohawk/jf-scrunchee-sync): the other plugin, which sets the app up for the whole family

## Built with AI

I used [Claude Code](https://claude.com/claude-code) to build this.  It wrote most of the code.  I decided what it should do and tested it on my own library.

## Help and bugs

This is a hobby project.  You can open an [issue](https://github.com/migingermohawk/jf-scrunchee-nfo-manager/issues) and I'll have a look when I can, but I can't promise a fix, and I'm not taking pull requests.  Tell me which version of the plugin and of Jellyfin you're on, and what happened.  There's a bit more in [Contributing](CONTRIBUTING.md).

## Build it yourself

```sh
dotnet build --configuration Release
dotnet test tests
```

It's built for Jellyfin **10.11**.  Other versions, including 12, will show it as *Not supported*.

## Licence

[GPL-3.0](LICENSE), the same as the Jellyfin packages it uses.
