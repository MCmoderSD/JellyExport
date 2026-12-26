// JellyExport for the desktop web UI: "Export" / "Export all" in the item menu, a header button and the exports page.
(() => {
    'use strict';

    const ROUTE = '#/jellyexport';   // Jellyfin's router knows no such page and keeps header and URL; ours is laid over it
    const ICON = 'video_settings';
    const ownJobs = new Set();       // single exports started in this tab are downloaded automatically
    let trigger = null;              // element that opened the current menu
    let dialog = null;
    let page = null;
    let jobs = [];
    let userId = null;
    let route = '';
    let nextPoll = 0;
    let polling = false;

    // Cosmetic only: apps and TV/mobile layouts get nothing. Access is checked by the server.
    const isDesktop = () => !window.NativeShell && document.documentElement.classList.contains('layout-desktop');
    const isActive = job => job.State === 'Queued' || job.State === 'Running' || job.State === 'Waiting';

    const api = (path, params) => ApiClient.getUrl('JellyExport/' + path, params);
    const get = (path, params) => ApiClient.ajax({ type: 'GET', url: api(path, params), dataType: 'json' });
    const post = (path, body) => ApiClient.ajax({ type: 'POST', url: api(path), contentType: 'application/json', dataType: 'json', data: JSON.stringify(body) });
    const remove = (path, params) => ApiClient.ajax({ type: 'DELETE', url: api(path, params) }).catch(() => {}).then(pollNow);

    // ApiClient rejects with the fetch Response; the server sends its message as plain text.
    async function errorText(error) {
        const text = await error?.text?.().catch(() => '');
        return text || error?.statusText || error?.message || 'Request failed';
    }

    function download(job) {
        const link = document.createElement('a');
        link.href = api(`Jobs/${job.Id}/Download`, { token: job.Token });
        link.download = job.Name;
        document.body.appendChild(link);
        link.click();
        link.remove();
    }

    // ---- menu entries ----

    const remember = e => {
        if (e.target.closest && !e.target.closest('.dialogContainer, .jellyexport-dialog')) trigger = e.target;
    };
    document.addEventListener('click', remember, true);
    document.addEventListener('contextmenu', remember, true);

    // Jellyfin appends every action sheet directly to <body>.
    new MutationObserver(mutations => {
        for (const node of mutations.flatMap(m => [...m.addedNodes])) {
            const sheet = node.nodeType === 1 && node.querySelector('.actionSheet');
            if (sheet) addMenuEntry(sheet);
        }
    }).observe(document.body, { childList: true });

    // Which item does the menu belong to? The details page also knows the chosen version and tracks.
    function contextOf(element) {
        if (!element) return null;
        const details = element.closest('.btnMoreCommands')?.closest('.page');
        const source = details?.querySelector('.selectSource');
        if (source) {
            const itemId = new URLSearchParams(location.hash.split('?')[1]).get('id') || source.value;
            return itemId && {
                itemId,
                mediaSourceId: source.value,
                audio: details.querySelector('.selectAudio')?.value,
                subtitle: details.querySelector('.selectSubtitles')?.value
            };
        }

        const card = element.closest('[data-id]');
        return card && { itemId: card.getAttribute('data-id') };
    }

    async function addMenuEntry(sheet) {
        // Jellyfin offers these only to users who may download, and so do we.
        const entries = [
            { after: 'download', id: 'jellyexport', label: 'Export', types: ['Movie', 'Episode'], open: openDialog },
            { after: 'downloadall', id: 'jellyexportall', label: 'Export all', types: ['Series', 'Season'], open: openBatchDialog }
        ].map(e => ({ ...e, anchor: sheet.querySelector(`.actionSheetMenuItem[data-id="${e.after}"]`) })).filter(e => e.anchor);
        const context = entries.length && isDesktop() && contextOf(trigger);
        if (!context) return;

        const item = await ApiClient.getItem(ApiClient.getCurrentUserId(), context.itemId).catch(() => null);
        for (const { anchor, id, label, types, open } of entries) {
            if (!item || !types.includes(item.Type) || !anchor.isConnected) continue;
            const entry = anchor.cloneNode(true);
            entry.dataset.id = id;
            entry.querySelector('.actionSheetItemText').textContent = label;
            entry.querySelector('.actionsheetMenuItemIcon')?.classList.replace('file_download', ICON);
            entry.addEventListener('click', () => open(context));
            anchor.after(entry);
        }

        // The menu was positioned before it grew.
        const lowest = window.innerHeight - sheet.offsetHeight - 10;
        if (sheet.style.position === 'fixed' && parseFloat(sheet.style.top) > lowest) {
            sheet.style.top = Math.max(10, lowest) + 'px';
        }
    }

    // ---- dialogs, built like Jellyfin's own form dialogs ----

    const selectField = (name, label) => `
        <div class="selectContainer">
            <label class="selectLabel" for="je-${name}">${label}</label>
            <select class="emby-select-withcolor emby-select" id="je-${name}" name="${name}"></select>
            <div class="selectArrowContainer"><div style="visibility:hidden;display:none">0</div>
                <span class="selectArrow material-icons keyboard_arrow_down" aria-hidden="true"></span></div>
        </div>`;

    const settingsFields = () => selectField('height', 'Resolution') + selectField('subtitle', 'Subtitles (burned in)')
        + selectField('audio', 'Audio') + selectField('format', 'Audio format')
        + selectField('encoder', 'Codec') + selectField('mode', 'Quality') + `
        <div class="fieldDescription je-bitrate"></div>
        <div class="inputContainer je-cq">
            <label class="inputLabel" for="je-quality">CQ <output></output></label>
            <input type="range" id="je-quality" name="quality">
            <div class="fieldDescription">Lower looks better and gives a larger file.</div>
        </div>`;

    function createDialog(title) {
        dialog?.close();
        const element = dialog = document.createElement('dialog');
        element.className = 'jellyexport-dialog focuscontainer dialog dialog-fixedSize dialog-small formDialog opened';
        element.innerHTML = `
            <div class="formDialogHeader">
                <button type="button" class="btnCancel autoSize paper-icon-button-light" title="Back">
                    <span class="material-icons arrow_back" aria-hidden="true"></span></button>
                <h3 class="formDialogHeaderTitle"></h3>
            </div>
            <div class="formDialogContent smoothScrollY" style="padding-top:2em">
                <div class="dialogContentInner dialog-content-centered">
                    <form style="margin:auto">
                        <p class="je-message" role="alert">Loading…</p>
                        <div class="je-fields"></div>
                        <div class="formDialogFooter">
                            <button type="submit" class="raised button-submit block formDialogFooterItem emby-button" disabled>Export</button>
                        </div>
                    </form>
                </div>
            </div>`;
        element.querySelector('h3').textContent = title;
        element.addEventListener('keydown', e => e.stopPropagation()); // keep Jellyfin's shortcuts out
        element.addEventListener('close', () => {
            element.remove();
            if (dialog === element) dialog = null;
        });
        element.querySelector('.btnCancel').addEventListener('click', () => element.close());
        document.body.appendChild(element);
        element.showModal();
        return element;
    }

    function fill(select, entries, selected) {
        select.replaceChildren(...entries.map(([value, label]) => new Option(label, value)));
        select.value = entries.some(([value]) => String(value) === String(selected)) ? String(selected) : String(entries[0]?.[0] ?? '');
    }

    // Original bitrate or CQ. The original is offered and preselected only if the server knows it.
    function bindMode(element, label, hint) {
        const select = element.querySelector('[name=mode]');
        const show = () => {
            const original = select.value === 'original';
            element.querySelector('.je-cq').hidden = original;
            element.querySelector('.je-bitrate').textContent = original ? hint : '';
        };
        fill(select, [...(label ? [['original', label]] : []), ['cq', 'CQ']], 'original');
        select.addEventListener('change', show);
        show();
    }

    // Codec and quality, the same for one item and for many. Returns false if there is no encoder.
    function bindEncoders(element, encoders) {
        const select = element.querySelector('[name=encoder]');
        const range = element.querySelector('[name=quality]');
        const show = () => { element.querySelector('output').textContent = range.value; };
        const update = () => {
            const encoder = encoders.find(e => e.Id === select.value);
            if (!encoder) return;
            Object.assign(range, { min: encoder.Min, max: encoder.Max });
            range.value = encoder.Default;
            show();
        };
        fill(select, encoders.map(e => [e.Id, e.Label]), encoders[0]?.Id);
        select.addEventListener('change', update);
        range.addEventListener('input', show);
        update();
        element.querySelector('.je-message').textContent = encoders.length ? '' : 'No encoder is available. Ask your administrator.';
        element.querySelector('[type=submit]').disabled = !encoders.length;
        return encoders.length > 0;
    }

    function onSubmit(element, action) {
        element.querySelector('form').addEventListener('submit', async e => {
            e.preventDefault();
            const button = element.querySelector('[type=submit]');
            button.disabled = true;
            element.querySelector('.je-message').textContent = '';
            try {
                toast(await action());
                element.close();
                pollNow();
            } catch (error) {
                element.querySelector('.je-message').textContent = await errorText(error);
                button.disabled = false;
            }
        });
    }

    function toast(text) {
        const container = document.createElement('div');
        container.className = 'toastContainer';
        const element = document.createElement('div');
        element.className = 'toast';
        element.textContent = text;
        container.appendChild(element);
        document.body.appendChild(container);
        setTimeout(() => element.classList.add('toastVisible'), 50);
        setTimeout(() => container.remove(), 3500);
    }

    async function openDialog(context) {
        const element = createDialog('Export');
        const field = name => element.querySelector(`[name=${name}]`);

        let options;
        try {
            options = await get(`Items/${context.itemId}/Options`, context.mediaSourceId ? { mediaSourceId: context.mediaSourceId } : {});
        } catch (error) {
            element.querySelector('.je-message').textContent = await errorText(error);
            return;
        }

        element.querySelector('.je-fields').innerHTML = `
            <div class="inputContainer">
                <label class="inputLabel" for="je-name">Name</label>
                <input class="emby-input" id="je-name" name="name" maxlength="200">
            </div>` + settingsFields();

        // A track picked on the details page wins over the server's default.
        const picked = (value, list, fallback) => list.some(t => String(t.Index) === value) || value === '-1' ? value : fallback;

        field('name').value = options.Name;
        fill(field('height'), options.Resolutions.map(r => [r.Height, r.Label]), 0);
        fill(field('audio'), options.Audio.length ? options.Audio.map(a => [a.Index, a.Label]) : [[-1, 'None']],
            picked(context.audio, options.Audio, options.DefaultAudioIndex));
        fill(field('format'), [['Aac', 'AAC (high quality)'], ['Ac3', 'AC3 640k'], ['Copy', 'Original (unchanged)']], 'Aac');
        fill(field('subtitle'), [[-1, 'None'], ...options.Subtitles.map(s => [s.Index, s.Label])],
            picked(context.subtitle, options.Subtitles, options.DefaultSubtitleIndex));

        let formatChosen = false;
        const updateFormat = () => {
            const track = options.Audio.find(a => String(a.Index) === field('audio').value);
            field('format').querySelector('[value=Copy]').disabled = !track?.CanCopy;
            if (!formatChosen) field('format').value = track?.CanCopy ? 'Copy' : 'Aac'; // copying loses nothing
            else if (field('format').value === 'Copy' && !track?.CanCopy) field('format').value = 'Aac';
        };
        field('format').addEventListener('change', () => { formatChosen = true; });
        field('audio').addEventListener('change', updateFormat);
        updateFormat();
        bindMode(element,
            options.VideoBitrate && `Original bitrate (${(options.VideoBitrate / 1e6).toFixed(1)} Mbit/s)`,
            'Aims at the video bitrate of the source; converted audio makes the file smaller. H.264 needs more bitrate than AV1 or HEVC to look as good.');
        if (!bindEncoders(element, options.Encoders)) return;

        onSubmit(element, async () => {
            const job = await post('Jobs', {
                ItemId: options.ItemId,
                MediaSourceId: options.MediaSourceId,
                Name: field('name').value,
                Height: Number(field('height').value),
                AudioIndex: Number(field('audio').value),
                AudioFormat: field('format').value,
                SubtitleIndex: Number(field('subtitle').value),
                Encoder: field('encoder').value,
                Quality: Number(field('quality').value),
                OriginalBitrate: field('mode').value === 'original'
            });
            ownJobs.add(job.Id);
            return 'Export queued';
        });
    }

    async function openBatchDialog(context) {
        const element = createDialog('Export all');
        const field = name => element.querySelector(`[name=${name}]`);

        let options;
        try {
            options = await get(`Folders/${context.itemId}/Options`);
        } catch (error) {
            element.querySelector('.je-message').textContent = await errorText(error);
            return;
        }

        const total = options.EpisodeCount;
        const episodes = n => `${n} ${n === 1 ? 'episode' : 'episodes'}`;
        const choices = list => list.map(c => [c.Id, c.Id === 'default' || c.Id === 'none' ? c.Label : `${c.Label} (${c.Episodes} of ${total})`]);
        element.querySelector('.je-fields').innerHTML = `<p class="fieldDescription je-summary"></p>` + settingsFields();
        element.querySelector('.je-summary').textContent = episodes(total)
            + (options.Skipped ? `, ${options.Skipped} more cannot be exported` : '')
            + '. Where an episode lacks the chosen audio language its default track is used; a missing subtitle is left out.';
        element.querySelector('[type=submit]').textContent = `Export ${episodes(total)}`;

        fill(field('height'), options.Resolutions.map(r => [r.Height, r.Label]), 0);
        fill(field('audio'), choices(options.Audio), 'default');
        fill(field('format'), [['Copy', 'Original where possible, else AAC'], ['Aac', 'AAC (high quality)'], ['Ac3', 'AC3 640k']], 'Copy');
        fill(field('subtitle'), choices(options.Subtitles), 'default');
        const unknown = total - options.WithBitrate;
        bindMode(element,
            options.WithBitrate && 'Original bitrate of each episode',
            'Aims at the video bitrate of each source; converted audio makes the files smaller. H.264 needs more bitrate than AV1 or HEVC to look as good.'
                + (unknown ? ` ${episodes(unknown)} without a known bitrate will be encoded with CQ.` : ''));
        if (!bindEncoders(element, options.Encoders)) return;

        onSubmit(element, async () => {
            const created = await post('Batches', {
                ItemId: context.itemId,
                Height: Number(field('height').value),
                Audio: field('audio').value,
                AudioFormat: field('format').value,
                Subtitle: field('subtitle').value,
                Encoder: field('encoder').value,
                Quality: Number(field('quality').value),
                OriginalBitrate: field('mode').value === 'original'
            });
            return `${episodes(created.Count)} queued`;
        });
    }

    // ---- header button ----

    const headerButton = document.createElement('button');
    headerButton.type = 'button';
    headerButton.title = 'Exports';
    headerButton.setAttribute('aria-label', 'Exports');
    headerButton.innerHTML = `<span class="material-icons ${ICON}" aria-hidden="true"></span><span class="je-badge"></span>`;
    headerButton.addEventListener('click', () => {
        location.hash = ROUTE;
        tick(); // at once, or Jellyfin's "Page not found" flashes
    });

    // Left of SyncPlay; users without SyncPlay have cast or search there. Labels are translated, so none is used.
    const headerAnchor = () => document.querySelector('header [aria-controls="app-sync-play-menu"]')
        || document.querySelector('header [aria-controls="app-remote-play-menu"]')
        || document.querySelector('header a[href="#/search"]')
        || document.querySelector('.skinHeader .headerSyncButton, .skinHeader .headerSearchButton');

    function renderButton() {
        const anchor = userId && jobs.length && isDesktop() ? headerAnchor() : null;
        if (!anchor) {
            headerButton.remove();
            return;
        }

        // The header is re-rendered at will, so put the button back whenever it is gone.
        if (headerButton.nextElementSibling !== anchor) {
            const look = [...anchor.classList].filter(c => c !== 'hide' && !/sync|cast|search/i.test(c));
            headerButton.className = [...look, 'jellyexport-header'].join(' ');
            anchor.before(headerButton);
        }

        const active = jobs.filter(isActive).length;
        const badge = headerButton.querySelector('.je-badge');
        if (badge.textContent !== String(active)) badge.textContent = active;
        badge.hidden = !active;
    }

    // ---- exports page ----

    // Updates children in place, so a button is not replaced while the mouse is on it.
    function reconcile(container, items, keyOf, create, update) {
        const old = new Map([...container.children].map(c => [c.dataset.key, c]));
        items.forEach((item, index) => {
            const key = String(keyOf(item));
            let element = old.get(key);
            if (!element) {
                element = create(item);
                element.dataset.key = key;
            }
            old.delete(key);
            if (container.children[index] !== element) container.insertBefore(element, container.children[index] || null);
            update(element, item);
        });
        old.forEach(element => element.remove());
    }

    const fromHtml = html => {
        const template = document.createElement('template');
        template.innerHTML = html.trim();
        return template.content.firstElementChild;
    };

    const iconButton = (name, icon, title) => `
        <button type="button" class="paper-icon-button-light listItemButton ${name}" title="${title}" aria-label="${title}">
            <span class="material-icons ${icon}" aria-hidden="true"></span></button>`;

    function createRow() {
        const row = fromHtml(`
            <div class="listItem listItem-border">
                <span class="listItemIcon material-icons" aria-hidden="true"></span>
                <div class="listItemBody">
                    <div class="listItemBodyText"></div>
                    <div class="listItemBodyText secondary"></div>
                    <div class="je-bar"><div></div></div>
                </div>
                ${iconButton('je-download', 'file_download', 'Download')}${iconButton('je-remove', 'delete', 'Delete')}
            </div>`);
        row.querySelector('.je-download').addEventListener('click', () => download(row.job));
        row.querySelector('.je-remove').addEventListener('click', () => {
            ownJobs.delete(row.job.Id);
            remove(`Jobs/${row.job.Id}`);
        });
        return row;
    }

    function updateRow(row, job) {
        row.job = job;
        const [icon, status] = {
            Queued: ['schedule', `Queued, position ${job.QueuePosition}`],
            Waiting: ['schedule', 'Waiting for storage space. Delete finished exports.'],
            Running: [ICON, `Encoding ${Math.floor(job.Progress)} %`],
            Completed: ['check_circle', `${(job.Size / 1048576).toFixed(1)} MB`],
            Failed: ['error', job.Error]
        }[job.State];
        row.querySelector('.listItemIcon').className = `listItemIcon material-icons ${icon}`;
        const [name, secondary] = row.querySelectorAll('.listItemBodyText');
        name.textContent = job.Name;
        secondary.textContent = status;
        row.querySelector('.je-bar').hidden = job.State !== 'Running';
        row.querySelector('.je-bar > div').style.width = `${job.Progress}%`;
        row.querySelector('.je-download').hidden = job.State !== 'Completed';
        const button = row.querySelector('.je-remove');
        button.title = isActive(job) ? 'Cancel' : 'Delete';
        button.setAttribute('aria-label', button.title);
        button.firstElementChild.className = `material-icons ${isActive(job) ? 'close' : 'delete'}`;
    }

    function createGroup() {
        const group = fromHtml(`
            <section class="verticalSection">
                <div class="je-head">
                    <div class="je-title"><h3 class="sectionTitle"></h3><div class="fieldDescription"></div></div>
                    <button type="button" class="raised emby-button je-all">Download all</button>
                    <button type="button" class="raised emby-button je-clear"></button>
                </div>
                <div class="je-bar"><div></div></div>
                <div class="je-rows"></div>
            </section>`);
        // one after the other; the browser asks once whether this site may download several files
        group.querySelector('.je-all').addEventListener('click', () =>
            group.jobs.filter(j => j.State === 'Completed').forEach((job, i) => setTimeout(() => download(job), i * 500)));
        group.querySelector('.je-clear').addEventListener('click', () => {
            const id = group.jobs[0].BatchId;
            if (group.jobs.some(isActive)) remove(`Batches/${id}`, { includeFinished: false });
            else if (window.confirm('Delete all exports of this group?')) remove(`Batches/${id}`, { includeFinished: true });
        });
        return group;
    }

    function updateGroup(group, [key, members]) {
        group.jobs = members;
        const single = key === 'single';
        const done = members.filter(j => j.State === 'Completed').length;
        const failed = members.filter(j => j.State === 'Failed').length;
        const active = members.some(isActive);
        group.querySelector('h3').textContent = single ? 'Single exports' : members[0].BatchName;
        group.querySelector('.fieldDescription').textContent = single ? '' : `${done} of ${members.length} done${failed ? `, ${failed} failed` : ''}`;
        group.querySelector('.je-all').hidden = single || !done;
        const clear = group.querySelector('.je-clear');
        clear.hidden = single;
        clear.textContent = active ? 'Cancel remaining' : 'Delete all';
        const bar = group.querySelector('.je-head + .je-bar');
        bar.hidden = single || !active;
        bar.firstElementChild.style.width = `${members.reduce((sum, j) => sum + (j.State === 'Failed' ? 100 : j.Progress), 0) / members.length}%`;
        reconcile(group.querySelector('.je-rows'), single ? [...members].reverse() : members, j => j.Id, createRow, updateRow);
    }

    function renderPage() {
        if (!page) return;
        const groups = new Map();
        for (const job of jobs) {
            const key = job.BatchId || 'single';
            if (!groups.has(key)) groups.set(key, []);
            groups.get(key).push(job);
        }
        page.querySelector('.je-empty').hidden = jobs.length > 0;
        const running = ([, members]) => members.some(j => j.State === 'Running');
        const ordered = [...groups].reverse().sort((a, b) => running(b) - running(a)); // the running group, then newest first
        reconcile(page.querySelector('.je-groups'), ordered, ([key]) => key, createGroup, updateGroup);
    }

    // Shows or removes the page to match the address.
    function syncPage() {
        if (!(userId && location.hash === ROUTE && isDesktop())) {
            page?.remove();
            page = null;
            return;
        }

        if (!page) {
            page = fromHtml(`
                <div class="jellyexport-page">
                    <div class="padded-left padded-right padded-bottom-page">
                        <h2 class="sectionTitle">Exports</h2>
                        <p class="fieldDescription je-empty">No exports yet. Use Export in the menu of a movie, episode, season or series.</p>
                        <div class="je-groups"></div>
                    </div>
                </div>`);
            document.body.appendChild(page);
            renderPage();
        }

        const header = Math.max(0, ...[...document.querySelectorAll('header.MuiAppBar-root, .skinHeader')].map(h => h.offsetHeight));
        page.style.top = header + 'px';
        document.title = 'Exports';
    }

    // ---- polling ----

    function pollNow() {
        nextPoll = 0;
    }

    async function poll() {
        polling = true;
        nextPoll = Infinity; // a pollNow() during the request must survive it
        const user = userId;
        try {
            const result = await get('Jobs');
            if (user !== userId) return;
            jobs = result;
            for (const job of jobs.filter(j => ownJobs.has(j.Id))) {
                if (job.State === 'Completed') {
                    ownJobs.delete(job.Id);
                    download(job);
                } else if (job.State === 'Failed') {
                    ownJobs.delete(job.Id);
                    window.Dashboard?.alert(`Export failed: ${job.Name}\n${job.Error}`);
                }
            }
            renderPage();
            // only while something happens or someone is looking
            nextPoll = Math.min(nextPoll, Date.now() + (jobs.some(isActive) ? 2000 : location.hash === ROUTE ? 10000 : Infinity));
        } catch {
            nextPoll = Math.min(nextPoll, Date.now() + 10000);
        } finally {
            polling = false;
        }
    }

    function tick() {
        const user = window.ApiClient?.accessToken?.() ? ApiClient.getCurrentUserId() : null;
        if (user !== userId) {
            userId = user;
            jobs = [];
            ownJobs.clear();
            pollNow();
        }
        if (location.hash !== route) {
            route = location.hash;
            pollNow();
        }
        if (userId && !polling && Date.now() >= nextPoll) poll();
        syncPage();
        renderButton();
    }

    const styles = document.createElement('style');
    styles.textContent = `
        dialog.jellyexport-dialog { position: fixed; inset: 0; margin: auto; padding: 0; border: 0; color: inherit; overflow: hidden; }
        .jellyexport-dialog::backdrop { background: rgba(0, 0, 0, .7); }
        .jellyexport-dialog [hidden], .jellyexport-page [hidden], .jellyexport-header [hidden] { display: none !important; }
        .jellyexport-dialog form { width: 100%; max-width: 36em; }
        /* Jellyfin pads every dialog by 20em at the bottom; only the footer lies over ours. */
        .jellyexport-dialog .dialogContentInner { padding-bottom: 7em; }
        @media (min-width: 50em) {
            .jellyexport-dialog form { max-width: 52em; }
            .jellyexport-dialog .je-fields { display: grid; grid-template-columns: 1fr 1fr; column-gap: 1.5em; }
            .jellyexport-dialog .je-fields > :not(.selectContainer) { grid-column: 1 / -1; }
        }
        /* as tall as its content instead of Jellyfin's fixed 80 % */
        @media (min-width: 80em) and (min-height: 45em) {
            dialog.jellyexport-dialog { height: auto !important; max-height: 92vh !important; }
        }
        .jellyexport-dialog .je-message { color: #e53935; white-space: pre-line; }
        .jellyexport-dialog input[type=range] { width: 100%; accent-color: var(--jf-palette-primary-main, #00a4dc); }
        .jellyexport-header { position: relative; }
        .jellyexport-header .je-badge { position: absolute; top: .1em; right: 0; min-width: 1.6em; padding: 0 .3em; border-radius: 1em;
            background: var(--jf-palette-primary-main, #00a4dc); color: #fff; font-size: .7rem; line-height: 1.6em; }
        .jellyexport-page { position: fixed; left: 0; right: 0; bottom: 0; overflow-y: auto; z-index: 999;
            background: var(--jf-palette-background-default, #101010); }
        .jellyexport-page .je-head { display: flex; flex-wrap: wrap; align-items: center; gap: .8em; }
        .jellyexport-page .je-title { flex: 1; min-width: 12em; }
        .jellyexport-page .je-bar { height: .3em; margin: .4em 0; border-radius: .2em; overflow: hidden; background: rgba(128, 128, 128, .35); }
        .jellyexport-page .je-bar > div { height: 100%; background: var(--jf-palette-primary-main, #00a4dc); }`;
    document.head.appendChild(styles);

    // Jellyfin's router changes the address without an event, so look after clicks and regularly.
    document.addEventListener('click', () => setTimeout(tick, 100), true);
    window.addEventListener('popstate', () => setTimeout(tick, 0));
    setInterval(tick, 500);
})();
