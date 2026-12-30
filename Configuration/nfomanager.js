// Scrunchee NFO Manager settings page. Plain JS on Jellyfin's own
// components, so it follows the dashboard theme. Every value from the
// server (folder and file names, tag names, titles, summaries) goes
// through esc() before it is put into HTML.

const LOG = 'ScrunchNfoManager:';
const API = 'ScrunchNfoManager/v1/admin/';
const PLUGIN_ID = 'a420b514-4b20-4c11-bf81-9877d03f50de';
const TASK_CATEGORY = 'Scrunchee NFO Manager';

// The server's field keys, with the words the page shows.
const ENRICHMENT_FIELDS = [
    ['plot', 'Plot'], ['outline', 'Outline'], ['tagline', 'Tagline'], ['genre', 'Genres'],
    ['studio', 'Studio'], ['actor', 'Cast'], ['rating', 'Rating'], ['mpaa', 'Age rating'],
    ['premiered', 'Premiere date'], ['originaltitle', 'Original title'], ['status', 'Status'],
    ['country', 'Country'], ['set', 'Collection (movies)'], ['tag', 'TMDB keywords as tags']
];
const ARTWORK_FIELDS = [['poster', 'Posters'], ['fanart', 'Fanart'], ['seasonposter', 'Season posters']];

const KINDS = {
    tags: { path: 'mappings', add: 'Add a tag mapping', edit: 'Edit tag mapping', icon: 'sell', name: 'Tags', taskKey: 'ScrunchTaggerApplyAllMappings' },
    enrichment: {
        path: 'enrichment-mappings', add: 'Add an enrichment mapping', edit: 'Edit enrichment mapping', icon: 'auto_awesome', name: 'Enrichment',
        taskKey: 'ScrunchNfoManagerApplyEnrichment',
        one: 'Run on one title', oneHelp: 'A movie or show folder. Runs once now; nothing is saved.'
    },
    artwork: {
        path: 'image-resize-mappings', add: 'Add an artwork mapping', edit: 'Edit artwork mapping', icon: 'image', name: 'Artwork',
        taskKey: 'ScrunchNfoManagerApplyImageResize',
        one: 'Run on one title', oneHelp: 'A movie, show or season folder. Only the pictures directly in it are changed. Runs once now; nothing is saved.'
    }
};
const FOLDER_HELP = 'Everything in this folder and below it.';

const TASK_ICONS = {
    ScrunchTaggerApplyAllMappings: 'sell',
    ScrunchNfoManagerApplyEnrichment: 'auto_awesome',
    ScrunchNfoManagerApplyImageResize: 'image',
    ScrunchTaggerPurgeTag: 'delete_sweep'
};

const AREA_NAMES = { overview: 'Overview', tags: 'Tags', enrichment: 'Enrichment', artwork: 'Artwork', inspector: 'NFO inspector', settings: 'Settings', about: 'About' };

function esc(value) {
    return String(value === null || value === undefined ? '' : value)
        .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
}

// Jellyfin's confirm dialog puts its text in as HTML (sanitised, so no
// script runs, but markup still shows), so the message is escaped: a folder
// or tag name is shown exactly as it is. Dashboard.alert with a string is a
// toast that shows text as it is, so alerts are not escaped.
function confirmText(message, title, callback) {
    Dashboard.confirm(esc(message), title, callback);
}

function icon(name) {
    return '<span class="material-icons ' + name + '" aria-hidden="true"></span>';
}

// --- Talking to the server ---

function getJson(url) {
    return ApiClient.ajax({ type: 'GET', url: ApiClient.getUrl(API + url), dataType: 'json' });
}

function sendJson(method, url, body) {
    return ApiClient.ajax({
        type: method,
        url: ApiClient.getUrl(API + url),
        data: body === undefined ? undefined : JSON.stringify(body),
        contentType: body === undefined ? undefined : 'application/json',
        dataType: 'json'
    });
}

// For answers with no body (202 Accepted, 204 No Content).
function send(method, url, body) {
    return ApiClient.ajax({
        type: method,
        url: ApiClient.getUrl(API + url),
        data: body === undefined ? undefined : JSON.stringify(body),
        contentType: body === undefined ? undefined : 'application/json'
    });
}

// The server's own reason for a refusal, as plain text.
function reasonOf(err) {
    if (!err || typeof err.text !== 'function') {
        return Promise.resolve(err && err.message ? err.message : 'Something went wrong.');
    }
    return err.text().then(function (text) {
        if (!text) {
            return 'The server answered ' + (err.status || '?') + '.';
        }
        try {
            const parsed = JSON.parse(text);
            if (typeof parsed === 'string') {
                return parsed;
            }
            return parsed.title || parsed.detail || text;
        } catch (e) {
            return text;
        }
    }).catch(function () {
        return 'The server answered ' + (err.status || '?') + '.';
    });
}

// --- Formatting ---

function count(n) {
    return Number(n || 0).toLocaleString('en-GB');
}

function titles(n) {
    return n === 1 ? '1 title' : count(n) + ' titles';
}

function pictures(n) {
    return n === 1 ? '1 picture' : count(n) + ' pictures';
}

function bytes(n) {
    const v = n || 0;
    return v >= 1024 * 1024 ? (v / (1024 * 1024)).toFixed(1) + ' MB' : Math.round(v / 1024) + ' KB';
}

// How long a run took: "under 1 s", "12 s", "3 min 5 s", "2 h 14 min".
function duration(seconds) {
    if (seconds < 1) {
        return 'under 1 s';
    }
    const total = Math.round(seconds);
    if (total < 60) {
        return total + ' s';
    }
    if (total < 3600) {
        return Math.floor(total / 60) + ' min ' + (total % 60) + ' s';
    }
    return Math.floor(total / 3600) + ' h ' + Math.floor((total % 3600) / 60) + ' min';
}

// The end of a run's line: " · took 3 min 5 s", or "stopped after ..." for
// a run cut short. Nothing when no duration was recorded (0, older versions).
function runTime(seconds, end) {
    if (!(seconds > 0)) {
        return end === 'Stopped' ? 'stopped' : end === 'Failed' ? 'failed' : '';
    }
    if (end === 'Stopped') {
        return 'stopped after ' + duration(seconds);
    }
    if (end === 'Failed') {
        return 'failed after ' + duration(seconds);
    }
    return 'took ' + duration(seconds);
}

function when(utc) {
    if (!utc) {
        return '';
    }
    const d = new Date(utc);
    return d.toLocaleDateString('en-GB', { day: 'numeric', month: 'short' }) + ', '
        + d.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
}

function joinNames(names) {
    return names.length > 1 ? names.slice(0, -1).join(', ') + ' and ' + names[names.length - 1] : names.join('');
}

function quoted(list) {
    return joinNames((list || []).map(function (t) { return '“' + t + '”'; }));
}

function labelsOf(keys, table) {
    return (keys || []).map(function (k) {
        const hit = table.find(function (f) { return f[0] === k; });
        return hit ? hit[1].toLowerCase() : k;
    });
}

function shortPath(path) {
    const parts = String(path || '').split(/[\\/]/).filter(Boolean);
    return parts.slice(-2).join('/');
}

// --- The page ---

export default function (view) {
    const state = {
        area: 'overview',
        mappings: { tags: [], enrichment: [], artwork: [] },
        coverage: {},
        editing: { tags: null, enrichment: null, artwork: null },
        // 'mapping' (add or edit a mapping) or 'one' (run once on one title).
        formMode: { tags: 'mapping', enrichment: 'mapping', artwork: 'mapping' },
        chips: [],
        // Every tag on the server, loaded only when the tag field or the
        // Danger zone needs it (NFO-17): null until then.
        allTags: null,
        tagsLoading: null,
        keySet: false,
        newItems: { Enabled: false, DelaySeconds: 60 },
        activity: [],
        purge: null,
        version: '',
        running: [],
        // Run now presses still being followed to their end:
        // { kind, id, key, baseline } where baseline is the task's last end
        // time before the press.
        waiting: [],
        loadedNfo: null,
        browse: { kind: null, stack: [], root: null, includeFiles: false },
        pollTimer: null
    };

    const $ = function (selector) { return view.querySelector(selector); };
    const panel = function (area) { return view.querySelector('[data-area-panel="' + area + '"]'); };
    const form = function (kind) { return view.querySelector('[data-form="' + kind + '"]'); };
    const field = function (kind, name) { return form(kind).querySelector('[data-field="' + name + '"]'); };

    // --- Areas and the phone menu ---

    function showArea(area) {
        state.area = area;
        view.querySelectorAll('[data-area-panel]').forEach(function (p) {
            p.hidden = p.getAttribute('data-area-panel') !== area;
        });
        view.querySelectorAll('.nfoSide [data-area]').forEach(function (b) {
            const current = b.getAttribute('data-area') === area;
            b.classList.toggle('navMenuOption-selected', current);
            if (current) {
                b.setAttribute('aria-current', 'page');
            } else {
                b.removeAttribute('aria-current');
            }
        });
        $('#nfoMenuCurrent').textContent = AREA_NAMES[area];
        setMenu(false);
        if (area === 'overview') {
            refreshTasks();
        } else if (area === 'settings') {
            loadTags();
        }
        managePolling();
    }

    function setMenu(open) {
        view.classList.toggle('nfoMenuOpen', open);
        $('#nfoMenuButton').setAttribute('aria-expanded', String(open));
    }

    // --- Loading ---

    function loadAll() {
        const quiet = function (fallback) {
            return function (err) {
                console.warn(LOG, 'load failed', err);
                return fallback;
            };
        };
        return Promise.all([
            getJson('mappings').catch(quiet([])),
            getJson('enrichment-mappings').catch(quiet([])),
            getJson('image-resize-mappings').catch(quiet([])),
            getJson('settings').catch(quiet({ TmdbApiKeySet: false })),
            getJson('item-added-settings').catch(quiet({ Enabled: false, DelaySeconds: 60 })),
            getJson('item-added-activity').catch(quiet([])),
            getJson('purge-status').catch(quiet(null)),
            ApiClient.getInstalledPlugins().catch(quiet([]))
        ]).then(function (r) {
            state.mappings.tags = r[0] || [];
            state.mappings.enrichment = r[1] || [];
            state.mappings.artwork = r[2] || [];
            state.keySet = !!(r[3] && r[3].TmdbApiKeySet);
            state.newItems = r[4] || state.newItems;
            state.activity = r[5] || [];
            state.purge = r[6];
            // Tags may have changed (a run, a purge): read them again when next needed.
            state.allTags = null;
            const plugin = (r[7] || []).find(function (p) { return (p.Id || '').replace(/-/g, '') === PLUGIN_ID.replace(/-/g, ''); });
            state.version = plugin ? plugin.Version : '';
            Object.keys(KINDS).forEach(renderList);
            renderSettings();
            renderOverview();
            if (state.area === 'settings' || !form('tags').hidden) {
                loadTags();
            }
            return loadCoverage();
        });
    }

    // The server's tags, for the tag suggestions and the Danger zone list.
    // Building the list reads every taggable item on the server, so it
    // waits until one of those is used.
    function loadTags() {
        if (state.allTags) {
            return Promise.resolve(state.allTags);
        }
        if (!state.tagsLoading) {
            state.tagsLoading = getJson('tags').catch(function (err) {
                console.warn(LOG, 'could not load the tags', err);
                return [];
            }).then(function (tags) {
                state.allTags = tags || [];
                state.tagsLoading = null;
                renderPurgeList();
                renderSuggestions();
                return state.allTags;
            });
        }
        return state.tagsLoading;
    }

    // Which libraries each mapping's folder reaches, for its row.
    function loadCoverage() {
        const folders = [];
        Object.keys(KINDS).forEach(function (kind) {
            state.mappings[kind].forEach(function (m) {
                if (folders.indexOf(m.FolderPath) < 0 && !state.coverage[m.FolderPath]) {
                    folders.push(m.FolderPath);
                }
            });
        });
        return Promise.all(folders.map(function (folder) {
            return getJson('browse?path=' + encodeURIComponent(folder)).then(function (result) {
                state.coverage[folder] = result.Libraries || [];
            }).catch(function () {
                state.coverage[folder] = [];
            });
        })).then(function () {
            Object.keys(KINDS).forEach(renderList);
        });
    }

    // --- Mapping lists ---

    function describe(kind, m) {
        const libraries = (state.coverage[m.FolderPath] || []).map(function (l) { return l.Name; });
        const parts = [];
        if (libraries.length) {
            parts.push(joinNames(libraries));
        }
        if (kind === 'tags') {
            parts.push((m.Action === 'Remove' ? 'Takes off ' : 'Adds ') + quoted(m.TagNames));
        } else if (kind === 'enrichment') {
            parts.push((m.Overwrite ? 'Replaces ' : 'Fills in ') + joinNames(labelsOf(m.Fields, ENRICHMENT_FIELDS)));
        } else {
            let text = 'Posters to ' + m.TargetSizeKb + ' KB, fanart to ' + m.FanartTargetSizeKb + ' KB';
            if ((m.ArtworkFields || []).length) {
                text += ', fetches ' + joinNames(labelsOf(m.ArtworkFields, ARTWORK_FIELDS));
            }
            parts.push(text);
        }
        parts.push(m.ScheduledRun ? 'On schedule' : 'Only with Run now');
        return parts.join(' · ');
    }

    function lastRun(kind, m) {
        return m.LastRunAtUtc ? 'Last run ' + when(m.LastRunAtUtc) + ': ' + lastRunText(kind, m) : 'Not run yet';
    }

    // What the last run did and how long it took, without its date.
    function lastRunText(kind, m) {
        const time = runTime(m.LastRunDurationSeconds, m.LastRunEnd);
        if (m.LastRunEnd === 'Stopped' || m.LastRunEnd === 'Failed') {
            // A run cut short has no counts, only how long it ran.
            return time + (m.LastRunEnd === 'Failed' ? ' (see the server log)' : '');
        }
        let text;
        if (kind === 'tags') {
            text = (m.LastRunAction === 'Remove' ? 'took the tags off ' : 'tagged ') + count(m.LastRunItemsChanged) + ' of ' + titles(m.LastRunItemsScanned);
        } else if (kind === 'enrichment') {
            text = 'changed ' + count(m.LastRunItemsEnriched) + ' of ' + titles(m.LastRunItemsScanned);
            if (m.LastRunItemsSkipped) {
                text += ' (' + count(m.LastRunItemsSkipped) + ' unchanged since their last run, skipped)';
            }
        } else {
            text = count(m.LastRunImagesResized) + ' pictures shrunk, ' + bytes(m.LastRunBytesSaved) + ' saved';
            if (m.LastRunArtworkPulled) {
                text += ', ' + count(m.LastRunArtworkPulled) + ' fetched';
            }
            if (m.LastRunItemsSkipped) {
                text += ', ' + count(m.LastRunItemsSkipped) + ' fetched lately, not fetched again';
            }
            text += ', in ' + titles(m.LastRunItemsScanned);
        }
        return text + (time ? ' · ' + time : '');
    }

    function coverageWarning(kind, m) {
        const libraries = state.coverage[m.FolderPath] || [];
        if (kind !== 'artwork' || libraries.length < 2) {
            return '';
        }
        const skipped = libraries.filter(function (l) { return l.ArtworkSkipped; }).map(function (l) { return l.Name; });
        let text = 'Covers ' + libraries.length + ' libraries';
        if (skipped.length) {
            text += '; ' + joinNames(skipped) + (skipped.length > 1 ? ' are' : ' is') + ' skipped (home videos and photos)';
        }
        return text + '.';
    }

    function renderList(kind) {
        const list = view.querySelector('[data-list="' + kind + '"]');
        const mappings = state.mappings[kind];
        if (kind === 'enrichment') {
            panel('enrichment').querySelector('[data-needs-key]').hidden = state.keySet;
        }
        if (!mappings.length) {
            list.innerHTML = '<div class="listItem"><div class="listItemBody"><div class="listItemBodyText secondary">No mappings yet.</div></div></div>';
            return;
        }
        list.innerHTML = mappings.map(function (m) {
            const warning = coverageWarning(kind, m);
            const id = esc(m.Id);
            return '<div class="listItem listItem-border" data-row="' + id + '">'
                + '<span class="material-icons listItemIcon listItemIcon-transparent folder" aria-hidden="true"></span>'
                + '<div class="listItemBody three-line">'
                + '<div class="listItemBodyText">' + esc(m.FolderPath) + '</div>'
                + '<div class="listItemBodyText secondary">' + esc(describe(kind, m)) + '</div>'
                + '<div class="listItemBodyText secondary">' + esc(lastRun(kind, m)) + '</div>'
                + (warning ? '<div class="listItemBodyText">' + icon('warning') + ' ' + esc(warning) + '</div>' : '')
                + '</div>'
                + '<div class="nfoRowActions">'
                + '<button is="paper-icon-button-light" type="button" class="listItemButton" data-action="preview" data-kind="' + kind + '" data-id="' + id + '" title="Preview" aria-label="Preview" aria-expanded="false">' + icon('visibility') + '</button>'
                + '<button is="paper-icon-button-light" type="button" class="listItemButton" data-action="run" data-kind="' + kind + '" data-id="' + id + '" title="Run now" aria-label="Run now">' + icon('play_arrow') + '</button>'
                + '<button is="paper-icon-button-light" type="button" class="listItemButton" data-action="edit" data-kind="' + kind + '" data-id="' + id + '" title="Edit" aria-label="Edit">' + icon('edit') + '</button>'
                + '</div></div>'
                + '<div class="nfoPreview" data-preview="' + id + '" role="status" hidden></div>';
        }).join('');
    }

    function rowNote(id, html) {
        const box = view.querySelector('[data-preview="' + CSS.escape(id) + '"]');
        if (box) {
            box.innerHTML = html;
            box.hidden = false;
        }
        return box;
    }

    function togglePreview(kind, id, button) {
        const box = view.querySelector('[data-preview="' + CSS.escape(id) + '"]');
        if (!box.hidden && button.getAttribute('aria-expanded') === 'true') {
            box.hidden = true;
            button.setAttribute('aria-expanded', 'false');
            button.innerHTML = icon('visibility');
            return;
        }
        button.setAttribute('aria-expanded', 'true');
        button.innerHTML = icon('visibility_off');
        rowNote(id, '<p class="fieldDescription">Looking…</p>');
        getJson(KINDS[kind].path + '/' + encodeURIComponent(id) + '/preview').then(function (p) {
            rowNote(id, '<p>' + esc(p.Summary) + '</p>'
                + (p.Lines || []).map(function (l) { return '<p class="fieldDescription">' + esc(l) + '</p>'; }).join(''));
        }).catch(function (err) {
            reasonOf(err).then(function (r) { rowNote(id, '<p>' + esc(r) + '</p>'); });
        });
    }

    // The row follows its run: progress while it goes, then the rows are
    // read again and the row says how it ended - even when the run is over
    // before the page first looks.
    // NFO-11: artwork runs have no undo, and enrichment with Overwrite
    // replaces what is there, so those ask first, naming the folder and the
    // libraries it covers. Tags and gap-filling enrichment only add.
    function runNow(kind, id) {
        const m = state.mappings[kind].find(function (x) { return x.Id === id; });
        const question = m ? runQuestion(kind, m.FolderPath, m, true) : null;
        if (!question) {
            startRun(kind, id);
            return;
        }
        confirmText(question, 'Run now', function (yes) {
            if (yes) {
                startRun(kind, id);
            }
        });
    }

    // The confirm text for a run, or null when it needs none. `settings`
    // has the mapping's fields (or the One title form's); `folderWide` says
    // whether it reaches every title under the folder.
    function runQuestion(kind, folder, settings, folderWide) {
        const libraries = folderWide ? state.coverage[folder] || [] : [];
        const names = libraries.map(function (l) { return l.Name; });
        const where = folder + (names.length ? ' (' + joinNames(names) + ')' : '');
        if (kind === 'artwork') {
            let text = folderWide
                ? 'Shrink every picture over its size in every title in ' + where + '?'
                : 'Shrink the pictures over their size in ' + where + '?';
            text += ' Posters to ' + settings.TargetSizeKb + ' KB, fanart to ' + settings.FanartTargetSizeKb + ' KB.';
            if ((settings.ArtworkFields || []).length) {
                text += ' It fetches ' + joinNames(labelsOf(settings.ArtworkFields, ARTWORK_FIELDS)) + ' from TMDB first, replacing what is there.';
            }
            const skipped = libraries.filter(function (l) { return l.ArtworkSkipped; }).map(function (l) { return l.Name; });
            if (skipped.length) {
                text += ' ' + joinNames(skipped) + (skipped.length > 1 ? ' are' : ' is') + ' left alone (home videos and photos).';
            }
            return text + ' There is no undo.';
        }
        if (kind === 'enrichment' && settings.Overwrite) {
            return 'Replace ' + joinNames(labelsOf(settings.Fields, ENRICHMENT_FIELDS)) + ' from TMDB for '
                + (folderWide ? 'every movie and show in ' : '') + where + '? Details that are there are replaced where TMDB\'s differ.';
        }
        return null;
    }

    function startRun(kind, id) {
        const key = KINDS[kind].taskKey;
        fetchTasks().then(function (tasks) {
            const baseline = lastEnd(tasks.find(function (t) { return t.Key === key; }));
            return send('POST', KINDS[kind].path + '/' + encodeURIComponent(id) + '/run').then(function () {
                state.waiting = state.waiting.filter(function (w) { return w.id !== id; });
                state.waiting.push({ kind: kind, id: id, key: key, baseline: baseline });
                rowNote(id, '<p>Started.</p>');
                setTimeout(refreshTasks, 800);
                managePolling();
            });
        }).catch(function (err) {
            reasonOf(err).then(function (r) { rowNote(id, '<p>' + esc(r) + '</p>'); });
        });
    }

    function lastEnd(task) {
        return task && task.LastExecutionResult ? task.LastExecutionResult.EndTimeUtc : null;
    }

    function progressBar(task) {
        const pct = Math.round(task.CurrentProgressPercentage || 0);
        return '<div class="itemProgressBar nfoBar" role="progressbar" aria-label="' + esc(task.Name) + '" aria-valuemin="0" aria-valuemax="100" aria-valuenow="' + pct + '">'
            + '<div class="itemProgressBarForeground" style="width:' + pct + '%"></div></div>';
    }

    function rowProgress(task) {
        const pct = Math.round(task.CurrentProgressPercentage || 0);
        return '<p>' + (task.State === 'Running' ? 'Running: ' + pct + '% done.' : 'Stopping…') + '</p>' + progressBar(task);
    }

    function rowResult(w, result) {
        const m = state.mappings[w.kind].find(function (x) { return x.Id === w.id; });
        switch (result && result.Status) {
            case 'Cancelled':
                return '<p>' + (m ? esc(lastRun(w.kind, m)) + '.' : 'Stopped before the end.') + '</p>';
            case 'Aborted':
                return '<p>Stopped when the server shut down.</p>';
            case 'Failed':
                return '<p>Failed: ' + esc(result.ErrorMessage || 'see the server log') + (m ? ' ' + esc(lastRun(w.kind, m)) + '.' : '') + '</p>';
            default:
                return '<p>Finished. ' + (m ? esc(lastRun(w.kind, m)) + '.' : '') + '</p>';
        }
    }

    // --- Mapping forms ---

    function renderFieldBoxes(kind, selected) {
        const table = kind === 'enrichment' ? ENRICHMENT_FIELDS : ARTWORK_FIELDS;
        view.querySelector('[data-fields="' + kind + '"]').innerHTML = table.map(function (f) {
            return '<div class="checkboxContainer"><label><input type="checkbox" is="emby-checkbox" data-value="' + f[0] + '"'
                + (selected.indexOf(f[0]) >= 0 ? ' checked' : '') + ' /><span>' + esc(f[1]) + '</span></label></div>';
        }).join('');
    }

    function checkedValues(kind) {
        return Array.prototype.map.call(
            view.querySelectorAll('[data-fields="' + kind + '"] input:checked'),
            function (i) { return i.getAttribute('data-value'); });
    }

    // The Enrichment and Artwork forms also run once on one title (mode
    // 'one'): the same fields and targets, sent to enrich-one/resize-one.
    function openForm(kind, mapping, mode) {
        const one = mode === 'one';
        state.formMode[kind] = one ? 'one' : 'mapping';
        state.editing[kind] = mapping ? mapping.Id : null;
        const f = form(kind);
        f.querySelector('[data-form-title]').textContent = one ? KINDS[kind].one : mapping ? KINDS[kind].edit : KINDS[kind].add;
        f.querySelectorAll('[data-edit-only]').forEach(function (b) { b.hidden = !mapping; });
        f.querySelectorAll('[data-mapping-only]').forEach(function (b) { b.hidden = one; });
        const help = f.querySelector('[data-folder-help]');
        if (help) {
            help.textContent = one ? KINDS[kind].oneHelp : FOLDER_HELP;
        }
        const folder = field(kind, 'folder');
        if (typeof folder.label === 'function') {
            folder.label(one ? 'Title' : 'Folder');
        }
        f.querySelector('[data-action="save"]').textContent = one ? 'Run now' : 'Save';
        f.querySelector('[data-action="cancel"]').textContent = one ? 'Close' : 'Cancel';
        oneResult(kind, '', []);
        folder.value = mapping ? mapping.FolderPath : '';
        field(kind, 'scheduled').checked = !!(mapping && mapping.ScheduledRun);
        if (kind === 'tags') {
            loadTags();
            state.chips = mapping ? (mapping.TagNames || []).slice() : [];
            renderChips();
            field('tags', 'tag').value = '';
            field('tags', 'action').value = mapping && mapping.Action === 'Remove' ? 'Remove' : 'Add';
        } else if (kind === 'enrichment') {
            renderFieldBoxes('enrichment', mapping ? mapping.Fields || [] : ['plot', 'tagline', 'genre']);
            field('enrichment', 'overwrite').checked = !!(mapping && mapping.Overwrite);
        } else {
            renderFieldBoxes('artwork', mapping ? mapping.ArtworkFields || [] : []);
            field('artwork', 'posterKb').value = mapping ? mapping.TargetSizeKb : 100;
            field('artwork', 'fanartKb').value = mapping ? mapping.FanartTargetSizeKb : 300;
        }
        f.hidden = false;
        f.scrollIntoView({ block: 'nearest' });
    }

    function closeForm(kind) {
        state.editing[kind] = null;
        state.formMode[kind] = 'mapping';
        form(kind).hidden = true;
    }

    function saveForm(kind) {
        if (state.formMode[kind] === 'one') {
            runOne(kind);
            return;
        }
        const folder = field(kind, 'folder').value.trim();
        const scheduled = field(kind, 'scheduled').checked;
        if (!folder) {
            Dashboard.alert('Choose a folder first.');
            return;
        }
        let body;
        if (kind === 'tags') {
            addChipFromInput();
            if (!state.chips.length) {
                Dashboard.alert('Add at least one tag.');
                return;
            }
            body = { FolderPath: folder, TagNames: state.chips, Action: field('tags', 'action').value, ScheduledRun: scheduled };
        } else if (kind === 'enrichment') {
            const fields = checkedValues('enrichment');
            if (!fields.length) {
                Dashboard.alert('Choose at least one detail.');
                return;
            }
            body = { FolderPath: folder, Fields: fields, Overwrite: field('enrichment', 'overwrite').checked, ScheduledRun: scheduled };
        } else {
            const posterKb = parseInt(field('artwork', 'posterKb').value, 10);
            const fanartKb = parseInt(field('artwork', 'fanartKb').value, 10);
            if (!(posterKb > 0) || !(fanartKb > 0)) {
                Dashboard.alert('Both sizes must be more than 0 KB.');
                return;
            }
            body = { FolderPath: folder, TargetSizeKb: posterKb, FanartTargetSizeKb: fanartKb, ArtworkFields: checkedValues('artwork'), ScheduledRun: scheduled };
        }
        const id = state.editing[kind];
        const request = id
            ? sendJson('PUT', KINDS[kind].path + '/' + encodeURIComponent(id), body)
            : sendJson('POST', KINDS[kind].path, body);
        Dashboard.showLoadingMsg();
        request.then(function () {
            closeForm(kind);
            return loadAll();
        }).catch(function (err) {
            return reasonOf(err).then(function (r) { Dashboard.alert('Not saved: ' + r); });
        }).then(function () {
            Dashboard.hideLoadingMsg();
        });
    }

    // --- One title: run once, nothing saved ---

    function oneResult(kind, summary, lines) {
        const box = form(kind).querySelector('[data-one-result]');
        if (!box) {
            return;
        }
        box.innerHTML = summary
            ? '<p class="infoBanner nfoInline">' + esc(summary) + '</p>'
                + lines.map(function (l) { return '<p class="fieldDescription">' + esc(l) + '</p>'; }).join('')
            : '';
        box.hidden = !summary;
        if (summary && box.scrollIntoView) {
            box.scrollIntoView({ block: 'nearest' });
        }
    }

    function runOne(kind) {
        const path = field(kind, 'folder').value.trim();
        if (!path) {
            Dashboard.alert('Choose a title first.');
            return;
        }
        let callServer;
        let settings;
        if (kind === 'enrichment') {
            const fields = checkedValues('enrichment');
            if (!fields.length) {
                Dashboard.alert('Choose at least one detail.');
                return;
            }
            settings = { Fields: fields, Overwrite: field('enrichment', 'overwrite').checked };
            callServer = function () {
                return sendJson('POST', 'enrich-one', { Path: path, Fields: settings.Fields, Overwrite: settings.Overwrite }).then(function (r) {
                    oneResult(kind, r.Enriched ? 'Details filled in from TMDB.' : 'Nothing changed.', r.Reason ? [r.Reason] : []);
                });
            };
        } else {
            const posterKb = parseInt(field('artwork', 'posterKb').value, 10);
            const fanartKb = parseInt(field('artwork', 'fanartKb').value, 10);
            if (!(posterKb > 0) || !(fanartKb > 0)) {
                Dashboard.alert('Both sizes must be more than 0 KB.');
                return;
            }
            settings = { ArtworkFields: checkedValues('artwork'), TargetSizeKb: posterKb, FanartTargetSizeKb: fanartKb };
            callServer = function () {
                return sendJson('POST', 'resize-one', {
                    Path: path, ArtworkFields: settings.ArtworkFields, TargetSizeKb: posterKb, FanartTargetSizeKb: fanartKb
                }).then(function (r) {
                    const parts = [];
                    if (r.ArtworkPulled > 0) {
                        parts.push('Fetched artwork from TMDB.');
                    }
                    parts.push(r.ImagesResized > 0
                        ? 'Shrunk ' + pictures(r.ImagesResized) + ', ' + bytes(r.BytesSaved) + ' saved.'
                        : 'No picture was shrunk.');
                    oneResult(kind, parts.join(' '), r.Lines || []);
                });
            };
        }
        const go = function () {
            oneResult(kind, 'Running…', []);
            Dashboard.showLoadingMsg();
            callServer().catch(function (err) {
                return reasonOf(err).then(function (r) { oneResult(kind, 'Not run: ' + r, []); });
            }).then(function () {
                Dashboard.hideLoadingMsg();
            });
        };
        const question = runQuestion(kind, path, settings, false);
        if (!question) {
            go();
            return;
        }
        confirmText(question, KINDS[kind].one, function (yes) {
            if (yes) {
                go();
            }
        });
    }

    function deleteMapping(kind, alsoTags) {
        const id = state.editing[kind];
        const message = alsoTags
            ? 'Remove this mapping and take its tags off every title in its folder?'
            : 'Remove this mapping? Titles keep what it already changed.';
        confirmText(message, 'Remove mapping', function (yes) {
            if (!yes) {
                return;
            }
            const query = kind === 'tags' ? '?alsoRemoveTag=' + (alsoTags ? 'true' : 'false') : '';
            Dashboard.showLoadingMsg();
            send('DELETE', KINDS[kind].path + '/' + encodeURIComponent(id) + query).then(function () {
                closeForm(kind);
                return loadAll();
            }).catch(function (err) {
                return reasonOf(err).then(function (r) { Dashboard.alert('Not removed: ' + r); });
            }).then(function () {
                Dashboard.hideLoadingMsg();
            });
        });
    }

    // --- Chosen tags (rows, as in Jellyfin's metadata editor) and suggestions ---

    function renderChips() {
        form('tags').querySelector('[data-chips]').innerHTML = state.chips.map(function (t) {
            return '<div class="listItem listItem-border">'
                + '<span class="material-icons listItemIcon listItemIcon-transparent sell" aria-hidden="true"></span>'
                + '<div class="listItemBody"><div class="listItemBodyText">' + esc(t) + '</div></div>'
                + '<button is="paper-icon-button-light" type="button" data-action="remove-chip" data-tag="' + esc(t) + '" aria-label="Remove ' + esc(t) + '" title="Remove">'
                + icon('remove_circle_outline') + '</button></div>';
        }).join('');
    }

    function addChip(tag) {
        const t = String(tag || '').trim();
        if (t && !state.chips.some(function (c) { return c.toLowerCase() === t.toLowerCase(); })) {
            state.chips.push(t);
            renderChips();
        }
    }

    function addChipFromInput() {
        const input = field('tags', 'tag');
        addChip(input.value);
        input.value = '';
        hideSuggestions();
    }

    function renderSuggestions() {
        const typed = field('tags', 'tag').value.trim().toLowerCase();
        const box = form('tags').querySelector('[data-suggestions]');
        const hits = typed ? (state.allTags || []).filter(function (t) {
            return t.toLowerCase().indexOf(typed) >= 0 && !state.chips.some(function (c) { return c.toLowerCase() === t.toLowerCase(); });
        }).slice(0, 8) : [];
        box.innerHTML = hits.map(function (t) {
            return '<button type="button" class="listItem" data-action="pick-tag" data-tag="' + esc(t) + '">' + esc(t) + '</button>';
        }).join('');
        box.hidden = !hits.length;
    }

    function hideSuggestions() {
        form('tags').querySelector('[data-suggestions]').hidden = true;
    }

    // --- Folder picker ---

    function openBrowse(kind) {
        state.browse = { kind: kind, stack: [], root: null, includeFiles: kind === 'inspector' };
        $('#nfoBrowseTitle').textContent = kind === 'inspector' ? 'Choose a folder or episode file'
            : state.formMode[kind] === 'one' ? 'Choose a title\'s folder' : 'Choose a folder';
        $('#nfoBrowseWarning').hidden = true;
        $('#nfoBrowseDialog').hidden = false;
        loadBrowse();
    }

    function closeBrowse() {
        $('#nfoBrowseDialog').hidden = true;
    }

    function currentBrowsePath() {
        const stack = state.browse.stack;
        return stack.length ? stack[stack.length - 1] : state.browse.root;
    }

    function loadBrowse() {
        const b = state.browse;
        const path = b.stack.length ? b.stack[b.stack.length - 1] : null;
        const query = [];
        if (path) {
            query.push('path=' + encodeURIComponent(path));
        }
        if (b.includeFiles) {
            query.push('includeFiles=true');
        }
        getJson('browse' + (query.length ? '?' + query.join('&') : '')).then(function (result) {
            if (!b.stack.length) {
                b.root = result.Root;
            }
            const shown = path || result.Root;
            $('#nfoBrowsePath').textContent = shown || 'Library folders';
            $('#nfoBrowseSelect').disabled = !shown;
            renderBrowseWarning(result.Libraries || []);
            const folders = (result.Children || []).map(function (p) {
                const name = shown ? p.split(/[\\/]/).filter(Boolean).pop() : p;
                return '<button type="button" class="listItem" data-action="browse-into" data-path="' + esc(p) + '" title="' + esc(p) + '">'
                    + '<span class="material-icons listItemIcon listItemIcon-transparent folder" aria-hidden="true"></span>'
                    + '<div class="listItemBody"><div class="listItemBodyText">' + esc(name) + '</div></div></button>';
            });
            const files = (result.Files || []).map(function (p) {
                return '<button type="button" class="listItem" data-action="browse-file" data-path="' + esc(p) + '" title="' + esc(p) + '">'
                    + '<span class="material-icons listItemIcon listItemIcon-transparent insert_drive_file" aria-hidden="true"></span>'
                    + '<div class="listItemBody"><div class="listItemBodyText">' + esc(p.split(/[\\/]/).pop()) + '</div></div></button>';
            });
            $('#nfoBrowseList').innerHTML = folders.concat(files).join('')
                || '<div class="listItem"><div class="listItemBody"><div class="listItemBodyText secondary">Nothing here.</div></div></div>';
            const first = $('#nfoBrowseList .listItem');
            if (first && first.focus) {
                first.focus();
            }
        }).catch(function (err) {
            reasonOf(err).then(function (r) { Dashboard.alert('Could not list that folder: ' + r); });
        });
    }

    // Artwork mappings only: say so when the folder reaches more than one library.
    function renderBrowseWarning(libraries) {
        const warning = $('#nfoBrowseWarning');
        if (state.browse.kind !== 'artwork' || state.formMode.artwork === 'one' || libraries.length < 2) {
            warning.hidden = true;
            return;
        }
        const names = libraries.map(function (l) { return l.Name; });
        const skipped = libraries.filter(function (l) { return l.ArtworkSkipped; }).map(function (l) { return l.Name; });
        let text = 'This folder covers ' + libraries.length + ' libraries: ' + joinNames(names) + '. ';
        if (skipped.length === libraries.length) {
            text += 'They are all home videos and photos libraries, so an artwork mapping here changes nothing.';
        } else if (skipped.length) {
            text += 'An artwork mapping here shrinks movie and show pictures in every one of them, except '
                + joinNames(skipped) + (skipped.length > 1 ? ', which are home videos and photos libraries.' : ', which is a home videos and photos library.');
        } else {
            text += 'An artwork mapping here shrinks movie and show pictures in every one of them.';
        }
        warning.textContent = text;
        warning.hidden = false;
    }

    function chooseBrowsePath(path) {
        const kind = state.browse.kind;
        closeBrowse();
        if (kind === 'inspector') {
            const input = $('#nfoInspectPath');
            if (input.value !== path) {
                input.value = path;
                forgetLoadedNfo();
            }
        } else {
            field(kind, 'folder').value = path;
        }
    }

    // --- NFO inspector (NFO-02: a save goes only to the file that was read) ---

    function forgetLoadedNfo() {
        state.loadedNfo = null;
        $('#nfoEditor').hidden = true;
        inspectMessage('');
    }

    function inspectMessage(text) {
        const box = $('#nfoInspectMessage');
        box.textContent = text;
        box.hidden = !text;
    }

    function readNfo() {
        const path = $('#nfoInspectPath').value.trim();
        if (!path) {
            inspectMessage('Choose a title first.');
            return;
        }
        forgetLoadedNfo();
        getJson('nfo-preview?path=' + encodeURIComponent(path)).then(function (p) {
            state.loadedNfo = { ItemId: p.ItemId, NfoPath: p.NfoPath, Path: path };
            $('#nfoEditorTitle').textContent = p.ItemName + ' · ' + p.NfoPath;
            $('#nfoRaw').value = p.Raw;
            $('#nfoSaveButton').textContent = 'Save to ' + shortPath(p.NfoPath);
            $('#nfoEditor').hidden = false;
        }).catch(function (err) {
            reasonOf(err).then(inspectMessage);
        });
    }

    function saveNfo() {
        const loaded = state.loadedNfo;
        if (!loaded || $('#nfoInspectPath').value.trim() !== loaded.Path) {
            forgetLoadedNfo();
            inspectMessage('Read the NFO again before saving.');
            return;
        }
        confirmText('Write this text to ' + loaded.NfoPath + '?', 'Save NFO', function (yes) {
            if (!yes) {
                return;
            }
            sendJson('POST', 'nfo-save', { ItemId: loaded.ItemId, NfoPath: loaded.NfoPath, Raw: $('#nfoRaw').value })
                .then(function (r) { inspectMessage('Saved to ' + r.NfoPath + '.'); })
                .catch(function (err) { reasonOf(err).then(function (r) { inspectMessage('Not saved: ' + r); }); });
        });
    }

    // --- Settings ---

    function keyStatus(ok, text) {
        $('#nfoKeyStatus').innerHTML = text ? icon(ok ? 'check_circle' : 'error_outline') + '<span>' + esc(text) + '</span>' : '';
    }

    function renderSettings() {
        const key = $('#nfoTmdbKey');
        key.value = '';
        key.setAttribute('placeholder', state.keySet ? 'Set (leave blank to keep)' : '');
        $('#nfoClearKey').hidden = !state.keySet;
        keyStatus(state.keySet, state.keySet ? 'Key saved' : 'No key yet');
        $('#nfoNewItemsOn').checked = !!state.newItems.Enabled;
        $('#nfoNewItemsDelay').value = state.newItems.DelaySeconds;
        renderPurgeList();
        const p = state.purge;
        $('#nfoLastPurge').textContent = p && p.AtUtc
            ? 'Last removed: “' + p.TagName + '” on ' + when(p.AtUtc) + ', ' + purgeText(p, 'from ') + '.'
            : '';
    }

    function saveKey() {
        const value = $('#nfoTmdbKey').value.trim();
        if (!value) {
            keyStatus(state.keySet, state.keySet ? 'Key kept' : 'Type a key first');
            return;
        }
        sendJson('POST', 'settings', { TmdbApiKey: value }).then(function (r) {
            state.keySet = r.TmdbApiKeySet;
            renderSettings();
            renderList('enrichment');
            renderOverview();
            keyStatus(true, 'Key saved');
        }).catch(function (err) { reasonOf(err).then(function (r) { keyStatus(false, r); }); });
    }

    function testKey() {
        keyStatus(true, 'Asking TMDB…');
        sendJson('POST', 'settings/tmdb-test', { TmdbApiKey: $('#nfoTmdbKey').value.trim() || null })
            .then(function (r) { keyStatus(r.Ok, r.Message); })
            .catch(function (err) { reasonOf(err).then(function (r) { keyStatus(false, r); }); });
    }

    function clearKey() {
        confirmText('Remove the saved TMDB key? Enrichment and fetching artwork stop until a new one is saved.', 'Clear key', function (yes) {
            if (!yes) {
                return;
            }
            sendJson('POST', 'settings', { TmdbApiKey: null, ClearTmdbApiKey: true }).then(function (r) {
                state.keySet = r.TmdbApiKeySet;
                renderSettings();
                renderList('enrichment');
                renderOverview();
                keyStatus(false, 'Key removed');
            }).catch(function (err) { reasonOf(err).then(function (r) { keyStatus(false, r); }); });
        });
    }

    function saveNewItems() {
        const delay = parseInt($('#nfoNewItemsDelay').value, 10);
        if (isNaN(delay) || delay < 0) {
            Dashboard.alert('The wait must be 0 seconds or more.');
            return;
        }
        sendJson('POST', 'item-added-settings', { Enabled: $('#nfoNewItemsOn').checked, DelaySeconds: delay }).then(function (r) {
            state.newItems = r;
            renderOverview();
            Dashboard.alert('Saved.');
        }).catch(function (err) { reasonOf(err).then(function (r) { Dashboard.alert('Not saved: ' + r); }); });
    }

    function renderPurgeList() {
        const purge = $('#nfoPurgeTag');
        const tags = state.allTags;
        // Nothing is chosen until the admin picks a tag, so the button can't
        // be pressed on whichever tag happens to sort first.
        purge.innerHTML = '<option value="">'
            + (tags === null ? 'Loading tags&hellip;' : tags.length ? 'Choose a tag&hellip;' : 'No tags on the server') + '</option>'
            + (tags || []).map(function (t) { return '<option value="' + esc(t) + '">' + esc(t) + '</option>'; }).join('');
        purge.value = '';
        updatePurgeButton();
    }

    function updatePurgeButton() {
        $('#nfoPurgeButton').disabled = !$('#nfoPurgeTag').value;
    }

    function purgeTag() {
        const tag = $('#nfoPurgeTag').value;
        if (!tag) {
            return;
        }
        confirmText('Remove the tag “' + tag + '” from every title on the server and its NFO file? There is no undo.', 'Remove a tag everywhere', function (yes) {
            if (!yes) {
                return;
            }
            send('POST', 'purge-tag', { TagName: tag }).then(function () {
                Dashboard.alert('Started. Overview shows its progress.');
                setTimeout(refreshTasks, 800);
            }).catch(function (err) { reasonOf(err).then(function (r) { Dashboard.alert('Not started: ' + r); }); });
        });
    }

    // --- Overview ---

    // A purge's outcome: what it did ("3 titles · took 2 s") with `lead`
    // in front, or only how long it ran when it was cut short.
    function purgeText(p, lead) {
        const time = runTime(p.DurationSeconds, p.End);
        if (p.End === 'Stopped' || p.End === 'Failed') {
            return time;
        }
        return lead + titles(p.ItemsChanged) + (time ? ' · ' + time : '');
    }

    function renderOverview() {
        const key = state.keySet ? 'TMDB key saved' : 'no TMDB key yet (Settings)';
        $('#nfoOverviewSub').textContent = 'NFO Manager ' + (state.version || '') + ' · ' + key;
        $('#nfoAboutVersion').textContent = 'Scrunchee NFO Manager' + (state.version ? ', version ' + state.version : '') + '.';

        const recent = [];
        Object.keys(KINDS).forEach(function (kind) {
            state.mappings[kind].forEach(function (m) {
                if (m.LastRunAtUtc) {
                    recent.push({ at: m.LastRunAtUtc, icon: KINDS[kind].icon, title: KINDS[kind].name + ' · ' + m.FolderPath, text: lastRunText(kind, m) });
                }
            });
        });
        if (state.purge && state.purge.AtUtc) {
            recent.push({ at: state.purge.AtUtc, icon: 'delete_sweep', title: 'Removed a tag everywhere · “' + state.purge.TagName + '”', text: purgeText(state.purge, 'taken off ') });
        }
        state.activity.forEach(function (a) {
            const summary = a.Summary || '';
            recent.push({ at: a.ProcessedAtUtc, icon: 'fiber_new', title: 'New item · ' + a.ItemName, text: summary.length > 140 ? summary.slice(0, 139) + '…' : summary });
        });
        recent.sort(function (x, y) { return new Date(y.at) - new Date(x.at); });
        $('#nfoRecent').innerHTML = recent.length
            ? recent.slice(0, 8).map(function (r) {
                return '<div class="listItem listItem-border">'
                    + '<span class="material-icons listItemIcon listItemIcon-transparent ' + r.icon + '" aria-hidden="true"></span>'
                    + '<div class="listItemBody two-line"><div class="listItemBodyText">' + esc(r.title) + '</div>'
                    + '<div class="listItemBodyText secondary">' + esc(when(r.at) + ' · ' + r.text) + '</div></div></div>';
            }).join('')
            : '<div class="listItem"><div class="listItemBody"><div class="listItemBodyText secondary">Nothing has run yet.</div></div></div>';

        $('#nfoNewItemsLine').textContent = state.newItems.Enabled
            ? 'On: mappings set to run on schedule also run on each new title, ' + state.newItems.DelaySeconds + ' seconds after it arrives, one at a time.'
            : 'Off. Turn it on in Settings to process new titles as they arrive.';
        renderRunning();
    }

    function renderRunning() {
        const running = state.running;
        $('#nfoRunning').innerHTML = running.length
            ? running.map(function (t) {
                const pct = Math.round(t.CurrentProgressPercentage || 0);
                return '<div class="listItem listItem-border">'
                    + '<span class="material-icons listItemIcon listItemIcon-transparent ' + (TASK_ICONS[t.Key] || 'sync') + '" aria-hidden="true"></span>'
                    + '<div class="listItemBody two-line"><div class="listItemBodyText">' + esc(t.Name) + '</div>'
                    + '<div class="listItemBodyText secondary">' + (t.State === 'Running' ? pct + '% done' : 'Stopping') + '</div>'
                    + progressBar(t) + '</div>'
                    + '<button is="paper-icon-button-light" type="button" class="listItemButton" data-action="stop-task" data-id="' + esc(t.Id) + '" title="Stop" aria-label="Stop">' + icon('stop') + '</button>'
                    + '</div>';
            }).join('')
            : '<div class="listItem"><div class="listItemBody"><div class="listItemBodyText secondary">Nothing is running.</div></div></div>';
    }

    // This plugin's scheduled tasks, idle or not.
    function fetchTasks() {
        return ApiClient.getJSON(ApiClient.getUrl('ScheduledTasks', { isHidden: false })).then(function (tasks) {
            return (tasks || []).filter(function (t) { return t.Category === TASK_CATEGORY; });
        });
    }

    function refreshTasks() {
        return fetchTasks().then(function (ours) {
            const running = ours.filter(function (t) { return t.State !== 'Idle'; });
            const wasRunning = state.running.length > 0;
            state.running = running;
            renderRunning();
            const finished = [];
            state.waiting = state.waiting.filter(function (w) {
                const task = ours.find(function (t) { return t.Key === w.key; });
                if (!task) {
                    return false;
                }
                if (task.State !== 'Idle') {
                    rowNote(w.id, rowProgress(task));
                    return true;
                }
                if (lastEnd(task) !== w.baseline) {
                    finished.push({ w: w, result: task.LastExecutionResult });
                    return false;
                }
                // Queued, not started yet.
                return true;
            });
            if (finished.length || (wasRunning && !running.length)) {
                loadAll().then(function () {
                    finished.forEach(function (f) { rowNote(f.w.id, rowResult(f.w, f.result)); });
                });
            }
            managePolling();
        }).catch(function (err) {
            console.warn(LOG, 'could not read the scheduled tasks', err);
        });
    }

    function managePolling() {
        const wanted = state.area === 'overview' || state.running.length > 0 || state.waiting.length > 0;
        if (wanted && !state.pollTimer) {
            state.pollTimer = setInterval(refreshTasks, 3000);
        } else if (!wanted && state.pollTimer) {
            clearInterval(state.pollTimer);
            state.pollTimer = null;
        }
    }

    function stopPolling() {
        if (state.pollTimer) {
            clearInterval(state.pollTimer);
            state.pollTimer = null;
        }
    }

    function stopTask(id) {
        ApiClient.ajax({ type: 'DELETE', url: ApiClient.getUrl('ScheduledTasks/Running/' + id) })
            .then(function () { setTimeout(refreshTasks, 500); })
            .catch(function (err) { reasonOf(err).then(function (r) { Dashboard.alert('Could not stop it: ' + r); }); });
    }

    // --- Events ---

    view.addEventListener('click', function (e) {
        const areaButton = e.target.closest('.nfoSide [data-area]');
        if (areaButton) {
            showArea(areaButton.getAttribute('data-area'));
            return;
        }
        if (e.target.closest('#nfoMenuButton')) {
            setMenu(!view.classList.contains('nfoMenuOpen'));
            return;
        }
        if (e.target === $('#nfoBrowseDialog')) {
            closeBrowse();
            return;
        }
        const button = e.target.closest('[data-action]');
        if (!button) {
            return;
        }
        const action = button.getAttribute('data-action');
        const kind = button.getAttribute('data-kind');
        const id = button.getAttribute('data-id');
        switch (action) {
            case 'add': openForm(kind, null); break;
            case 'one': openForm(kind, null, 'one'); break;
            case 'edit': openForm(kind, state.mappings[kind].find(function (m) { return m.Id === id; })); break;
            case 'cancel': closeForm(kind); break;
            case 'save': saveForm(kind); break;
            case 'delete': deleteMapping(kind, false); break;
            case 'delete-with-tags': deleteMapping(kind, true); break;
            case 'preview': togglePreview(kind, id, button); break;
            case 'run': runNow(kind, id); break;
            case 'remove-chip':
                state.chips = state.chips.filter(function (c) { return c !== button.getAttribute('data-tag'); });
                renderChips();
                break;
            case 'pick-tag': addChip(button.getAttribute('data-tag')); field('tags', 'tag').value = ''; hideSuggestions(); break;
            case 'browse': openBrowse(kind); break;
            case 'browse-into': state.browse.stack.push(button.getAttribute('data-path')); loadBrowse(); break;
            case 'browse-file': chooseBrowsePath(button.getAttribute('data-path')); break;
            case 'browse-up':
                if (state.browse.stack.length) {
                    state.browse.stack.pop();
                    loadBrowse();
                }
                break;
            case 'browse-cancel': closeBrowse(); break;
            case 'browse-select':
                if (currentBrowsePath()) {
                    chooseBrowsePath(currentBrowsePath());
                }
                break;
            case 'read-nfo': readNfo(); break;
            case 'save-nfo': saveNfo(); break;
            case 'save-key': saveKey(); break;
            case 'test-key': testKey(); break;
            case 'clear-key': clearKey(); break;
            case 'save-new-items': saveNewItems(); break;
            case 'purge-tag': purgeTag(); break;
            case 'stop-task': stopTask(id); break;
            default: break;
        }
    });

    // Picking a suggestion happens on mousedown, before the input's blur hides the list.
    view.addEventListener('mousedown', function (e) {
        if (e.target.closest('[data-action="pick-tag"]')) {
            e.preventDefault();
        }
    });

    const tagInput = field('tags', 'tag');
    tagInput.addEventListener('keydown', function (e) {
        if (e.key === 'Enter') {
            e.preventDefault();
            addChipFromInput();
        } else if (e.key === 'Escape') {
            hideSuggestions();
        }
    });
    tagInput.addEventListener('input', renderSuggestions);
    tagInput.addEventListener('blur', function () { setTimeout(hideSuggestions, 150); });
    $('#nfoPurgeTag').addEventListener('change', updatePurgeButton);

    view.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && !$('#nfoBrowseDialog').hidden) {
            closeBrowse();
        }
    });

    view.addEventListener('viewshow', function () {
        showArea(state.area);
        Dashboard.showLoadingMsg();
        loadAll().catch(function (err) {
            console.error(LOG, 'loading the page failed', err);
        }).then(function () {
            Dashboard.hideLoadingMsg();
        });
    });
    view.addEventListener('viewhide', stopPolling);
    view.addEventListener('viewdestroy', stopPolling);
}
