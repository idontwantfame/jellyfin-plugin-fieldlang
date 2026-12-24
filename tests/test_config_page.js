// Runs the real settings page in a headless browser with stand-ins for Jellyfin's globals.
// Needs only Node and an installed Chrome or Chromium: node --test tests/test_config_page.js
// CHROME names another browser, CONFIG_PAGE another version of the page.
'use strict';

const assert = require('node:assert/strict');
const { execFile } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { describe, test } = require('node:test');

const PAGE = process.env.CONFIG_PAGE
    || path.join(__dirname, '../Jellyfin.Plugin.FieldLang/Configuration/configPage.html');
const BROWSERS = [
    process.env.CHROME,
    '/usr/bin/google-chrome',
    '/usr/bin/chromium',
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
].filter(Boolean);
const BROWSER_TIMEOUT_MS = 60000;

const field = (Name, Label, Lockable, RequiresLanguage) => ({ Name, Label, Lockable, RequiresLanguage });
const TITLE_FIELDS = [
    field('Name', 'Title', true, true), field('OriginalTitle', 'Display title rules', true, false),
    field('Overview', 'Description', true, true), field('Tagline', 'Tagline', false, true),
];
const SCHEMA = {
    Libraries: [
        { Id: 'aaa1', Name: 'Movies', CollectionType: 'movies' },
        { Id: 'bbb2', Name: 'Shows', CollectionType: 'tvshows' },
        { Id: 'ccc3', Name: 'Music', CollectionType: 'music' },
    ],
    ItemTypes: ['Movie', 'Series', 'Season', 'Episode'].map((Name, i) => ({
        Name, Fields: i < 2 ? TITLE_FIELDS : [TITLE_FIELDS[0], TITLE_FIELDS[2]],
    })),
};

const rule = (ItemType, Field, Language, more) => ({ ItemType, Field, Language, Lock: true, ...more });
const library = (LibraryId, LibraryName, ...Rules) => ({ LibraryId, LibraryName, Rules });
const settings = (...Libraries) => ({ TmdbApiKey: 'KEY', Libraries });
const DISPLAY_RULE = rule('Movie', 'OriginalTitle', '', {
    UseLanguageRules: true, DefaultUpdateDisplayTitle: false, DefaultTitleLanguage: '',
    LanguageRules: [{ Language: 'pl', UpdateDisplayTitle: true, TitleLanguage: '' }],
});
const displayTitles = settings(library('aaa1', 'Movies', DISPLAY_RULE));
const oneTitle = settings(library('aaa1', 'Movies', rule('Movie', 'Name', 'tr')));

/* global server, ApiClient, $, $$, open, wait, response, press, enter, preview, title */
/** Stand-ins and helpers. This function runs in the page, before its own script. */
function prepareBrowser(config, schema) {
    const copy = value => JSON.parse(JSON.stringify(value));
    window.server = { config, schema, saves: [], requests: [], alerts: [], messages: [], confirmations: 0, on: {} };
    window.$ = selector => document.querySelector(selector);
    window.$$ = selector => Array.from(document.querySelectorAll(selector));
    window.wait = ms => new Promise(resolve => setTimeout(resolve, ms || 20));
    window.response = (status, body) => ({ status, text: () => Promise.resolve(body) });
    window.confirm = () => { server.confirmations++; return true; };
    window.Dashboard = {
        showLoadingMsg() {}, hideLoadingMsg() {},
        alert(message) { server.alerts.push(message); },
        processPluginConfigurationUpdateResult() { server.messages.push('saved'); },
    };
    const answer = (url, body, fallback) => {
        server.requests.push({ url, body });
        const handler = Object.keys(server.on).find(key => url.startsWith(key));
        return handler ? Promise.resolve().then(() => server.on[handler](body, url)) : fallback();
    };
    window.ApiClient = {
        getUrl: url => url,
        getPluginConfiguration: () => Promise.resolve(copy(server.config)),
        updatePluginConfiguration: (id, value) => {
            server.saves.push(copy(value));
            server.config = copy(value);
            return Promise.resolve({});
        },
        getJSON: url => answer(url, undefined, () => Promise.resolve(copy(server.schema))),
        ajax: options => answer(options.url, options.data && JSON.parse(options.data), () => Promise.resolve({})),
    };
    window.open = async () => { $('#FieldLangConfigPage').dispatchEvent(new Event('pageshow')); await wait(); };
    window.press = async selector => { $(selector).click(); await wait(); };
    window.enter = (element, value) => { element.value = value; element.dispatchEvent(new Event('input', { bubbles: true })); };
    window.title = () => $('input[data-field="Name"][data-library="aaa1"][data-type="Movie"]');
    window.preview = (items, more) => {
        const result = {
            Token: 'token', Count: items.length, WouldChange: items.filter(i => i.WouldChange).length, Items: items, ...more,
        };
        server.on['FieldLang/OriginalTitles/DryRun'] = () => result;
        server.on['FieldLang/OriginalTitles/DryRun/Start'] = () => ({ Id: 'job', State: 'Completed', Result: result });
        // The longer address has to match first.
        server.on = Object.fromEntries(Object.entries(server.on).sort((a, b) => b[0].length - a[0].length));
        return press('#btnOriginalTitleDryRun');
    };
}

function findBrowser() {
    const browser = BROWSERS.find(candidate => fs.existsSync(candidate));
    assert.ok(browser, 'Chrome or Chromium is needed to test the settings page; set CHROME to its path');
    return browser;
}

/** Runs a scenario in the page and returns what it returned. */
async function inBrowser(config, scenario) {
    const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'fieldlang-page-'));
    try {
        const json = value => JSON.stringify(value).replaceAll('<', '\\u003c');
        const html = fs.readFileSync(PAGE, 'utf8')
            .replace('<script type="text/javascript">', start =>
                `<script>(${prepareBrowser})(${json(config)}, ${json(SCHEMA)});</script>${start}`)
            .replace('</body>', end => `<pre id="RESULT"></pre><script>
                (${scenario})().then(value => ({ value }), error => ({ error: String(error && error.stack || error) }))
                    .then(result => { $('#RESULT').textContent = encodeURIComponent(JSON.stringify(result)); });
                </script>${end}`);
        const file = path.join(folder, 'page.html');
        fs.writeFileSync(file, html);
        const dom = await new Promise((resolve, reject) => {
            execFile(findBrowser(), [
                '--headless', '--disable-gpu', '--no-first-run', '--disable-background-networking', '--disable-extensions',
                '--host-resolver-rules=MAP * ~NOTFOUND', `--user-data-dir=${path.join(folder, 'profile')}`,
                '--virtual-time-budget=30000', '--dump-dom', pathToFileURL(file).href,
            ], { maxBuffer: 64 * 1024 * 1024, timeout: BROWSER_TIMEOUT_MS }, (error, stdout) => (error ? reject(error) : resolve(stdout)));
        });
        const match = dom.match(/<pre id="RESULT">([^<]+)<\/pre>/);
        assert.ok(match, 'the scenario did not finish');
        const result = JSON.parse(decodeURIComponent(match[1]));
        assert.equal(result.error, undefined);
        return result.value;
    } finally {
        fs.rmSync(folder, { recursive: true, force: true, maxRetries: 5 });
    }
}

const fieldsOf = lib => lib.Rules.map(r => `${r.ItemType}.${r.Field}=${r.Language}`);

describe('settings page', { concurrency: 4 }, () => {
    test('AUDIT-004: nothing is saved when the settings could not be loaded', async () => {
        const result = await inBrowser(oneTitle, async () => {
            server.on['FieldLang/Schema'] = () => Promise.reject(response(500, ''));
            await open();
            $('#FieldLangConfigForm').requestSubmit();
            await press('#btnOriginalTitleDryRun');
            return { saves: server.saves, alerts: server.alerts };
        });
        assert.deepEqual(result.saves, []);
        assert.equal(result.alerts.length, 1);
    });

    test('AUDIT-004: nothing is saved while the settings are loading', async () => {
        const saves = await inBrowser(oneTitle, async () => {
            server.on['FieldLang/Schema'] = () => wait(500).then(() => server.schema);
            await open();
            $('#FieldLangConfigForm').requestSubmit();
            await wait();
            return server.saves;
        });
        assert.deepEqual(saves, []);
    });

    test('AUDIT-004: rules without a control on the page and the order of libraries are kept', async () => {
        const saved = await inBrowser(settings(
            library('gone9', 'Not available', rule('Movie', 'Overview', 'es')),
            library('bb-b2', 'Shows', rule('Series', 'Name', 'ja')),
            library('aaa1', 'Movies', rule('Movie', 'Overview', 'tr'), rule('Series', 'Overview', 'pl')),
            library('ccc3', 'Music', rule('Movie', 'Overview', 'it')),
        ), async () => {
            await open();
            enter(title(), 'de');
            await press('button[type=submit]');
            return server.saves[0];
        });
        assert.equal(saved.TmdbApiKey, 'KEY');
        assert.deepEqual(saved.Libraries.map(l => [l.LibraryId, fieldsOf(l)]), [
            ['gone9', ['Movie.Overview=es']],
            ['bb-b2', ['Series.Name=ja']],
            ['aaa1', ['Movie.Name=de', 'Movie.Overview=tr', 'Series.Overview=pl']],
            ['ccc3', ['Movie.Overview=it']],
        ]);
    });

    test('AUDIT-004: removed rules are removed, and saving twice works', async () => {
        const saves = await inBrowser(settings(library('aaa1', 'Movies', rule('Movie', 'Name', 'tr'), rule('Movie', 'Tagline', 'de'))), async () => {
            await open();
            enter(title(), '');
            await press('button[type=submit]');
            enter($('input[data-field="Tagline"]'), '');
            await press('button[type=submit]');
            return server.saves;
        });
        assert.deepEqual(saves.map(s => s.Libraries.map(fieldsOf)), [[['Movie.Tagline=de']], []]);
    });

    test('AUDIT-004: changes made elsewhere are not overwritten', async () => {
        const result = await inBrowser(oneTitle, async () => {
            await open();
            server.config.TmdbApiKey = 'NEWER KEY';
            await press('button[type=submit]');
            return { saves: server.saves, alerts: server.alerts };
        });
        assert.deepEqual(result.saves, []);
        assert.match(result.alerts[0], /changed elsewhere/);
    });

    test('AUDIT-004: an older slow load does not replace a newer one', async () => {
        const shown = await inBrowser(oneTitle, async () => {
            let count = 0;
            server.on['FieldLang/Schema'] = () => wait(++count === 1 ? 200 : 10).then(() => server.schema);
            await open();
            server.config.Libraries[0].Rules[0].Language = 'de';
            await open();
            await wait(400);
            return title().value;
        });
        assert.equal(shown, 'de');
    });

    test('AUDIT-004: saving after a rollback does not bring the removed rules back', async () => {
        for (const answer of ['Promise.reject(response(504, ""))', '({ Restored: 1, Skipped: 0, Failed: 0 })']) {
            const libraries = await inBrowser(displayTitles, `async () => {
                await open();
                server.on['FieldLang/OriginalTitles/Rollback'] = () => { server.config.Libraries[0].Rules = []; return ${answer}; };
                server.on['FieldLang/Schema'] = () => wait(200).then(() => server.schema);
                await press('#btnOriginalTitleRollback');
                $('#FieldLangConfigForm').requestSubmit();
                await wait(500);
                $('#FieldLangConfigForm').requestSubmit();
                await wait();
                return server.config.Libraries;
            }`);
            assert.deepEqual(libraries.flatMap(fieldsOf), []);
        }
    });

    test('AUDIT-016: a double click sends one request and reports its result', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            await preview([{ ItemId: 'id1', CurrentTitle: 'A', ProposedTitle: 'B', Reason: 'r', WouldChange: true }]);
            $('[data-sample-id]').checked = true;
            let count = 0;
            server.on['FieldLang/OriginalTitles/Approve'] = () => (++count === 1
                ? wait(10).then(() => ({ Updated: 1 })) : wait(30).then(() => Promise.reject(response(409, '"expired"'))));
            $('#btnOriginalTitleSamples').click();
            $('#btnOriginalTitleSamples').click();
            await wait(100);
            return { count, status: $('#FieldLangWorkflowStatus').textContent };
        });
        assert.equal(result.count, 1);
        assert.match(result.status, /^Applied 1 selected/);
    });

    test('AUDIT-016: the reason given by the server is shown, but not a proxy\'s error page', async () => {
        const shown = await inBrowser(displayTitles, async () => {
            const statuses = [];
            for (const [status, body] of [[400, '"There are no rules to approve."'], [502, '"<h1>Bad gateway</h1>"'], [503, '<h1>Maintenance</h1>']]) {
                await open();
                await preview([]);
                server.on['FieldLang/OriginalTitles/Approve'] = () => Promise.reject(response(status, body));
                await press('#btnOriginalTitleApprove');
                statuses.push($('#FieldLangWorkflowStatus').textContent);
            }
            return statuses;
        });
        assert.equal(shown[0], 'There are no rules to approve.');
        assert.match(shown[1], /did not confirm/);
        assert.match(shown[2], /did not confirm/);
    });

    test('AUDIT-016: failed samples are counted', async () => {
        const status = await inBrowser(displayTitles, async () => {
            await open();
            await preview([{ ItemId: 'id1', CurrentTitle: 'A', ProposedTitle: 'B', Reason: 'r', WouldChange: true }]);
            $('[data-sample-id]').checked = true;
            server.on['FieldLang/OriginalTitles/Approve'] = () => ({ Updated: 2, Unchanged: 0, Failed: 1 });
            await press('#btnOriginalTitleSamples');
            return $('#FieldLangWorkflowStatus').textContent;
        });
        assert.match(status, /Applied 2 .* 1 could not be written/);
    });

    test('AUDIT-016: a task that was running already is not reported as started', async () => {
        const statuses = await inBrowser(displayTitles, async () => {
            const seen = [];
            for (const State of ['Running', 'Idle']) {
                await open();
                await preview([]);
                server.on.ScheduledTasks = () => [{ Key: 'FieldLangApplyTask', Id: 'task', State }];
                await press('#btnOriginalTitleApprove');
                seen.push($('#FieldLangWorkflowStatus').textContent);
            }
            return seen;
        });
        assert.match(statuses[0], /already running/);
        assert.match(statuses[1], /has started/);
    });

    test('AUDIT-011: the page follows a preview on the server and survives a short interruption', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            let polls = 0;
            const done = { Token: 'token', Count: 3, WouldChange: 0, LookupsFailed: 1, Items: [] };
            server.on['FieldLang/OriginalTitles/DryRun/Progress/'] = () => {
                polls++;
                return polls === 2 ? Promise.reject(response(502, ''))
                    : polls < 4 ? { Id: 'job', State: 'Running', Processed: polls, Total: 3 } : { Id: 'job', State: 'Completed', Result: done };
            };
            server.on['FieldLang/OriginalTitles/DryRun/Start'] = () => ({ Id: 'job', State: 'Running', Processed: 0, Total: 0 });
            await press('#btnOriginalTitleDryRun');
            await wait(1200);
            const bar = $('#FieldLangPreviewProgress');
            const during = [bar.hidden, bar.value, bar.max, $('#btnFieldLangSave').disabled];
            await wait(10000);
            return { during, after: bar.hidden, polls, approve: $('#btnOriginalTitleApprove').disabled, text: $('#OriginalTitleDryRunResults').textContent };
        });
        assert.deepEqual(result.during, [false, 1, 3, true]);
        assert.deepEqual([result.after, result.polls, result.approve], [true, 4, false]);
        assert.match(result.text, /1 titles could not be checked/);
    });

    test('AUDIT-011: editing the settings during a preview discards its result', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            server.on['FieldLang/OriginalTitles/DryRun/Progress/'] = () => ({ Id: 'job', State: 'Completed', Result: { Token: 't', Items: [] } });
            server.on['FieldLang/OriginalTitles/DryRun/Start'] = () => ({ Id: 'job', State: 'Running', Processed: 0, Total: 1 });
            await press('#btnOriginalTitleDryRun');
            enter($('#txtTmdbApiKey'), 'OTHER');
            await wait(3000);
            return [$('#btnOriginalTitleApprove').disabled, $('#FieldLangWorkflowStatus').textContent];
        });
        assert.equal(result[0], true);
        assert.match(result[1], /changed during the preview/);
    });

    test('AUDIT-011: opening the page again during a preview is not reported as changed settings', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            server.on['FieldLang/OriginalTitles/DryRun/Progress/'] = () => ({ Id: 'job', State: 'Completed', Result: { Token: 't', Items: [] } });
            server.on['FieldLang/OriginalTitles/DryRun/Start'] = () => ({ Id: 'job', State: 'Running', Processed: 0, Total: 1 });
            await press('#btnOriginalTitleDryRun');
            await open();
            await wait(3000);
            return { alerts: server.alerts, status: $('#FieldLangWorkflowStatus').textContent, save: $('#btnFieldLangSave').disabled };
        });
        assert.deepEqual(result.alerts, []);
        assert.match(result.status, /^Ready/);
        assert.equal(result.save, false);
    });

    test('AUDIT-016: an edit made while the settings are being saved is not reported as saved', async () => {
        const result = await inBrowser(oneTitle, async () => {
            await open();
            const update = ApiClient.updatePluginConfiguration;
            ApiClient.updatePluginConfiguration = (id, value) => wait(300).then(() => update(id, value));
            await press('button[type=submit]');
            enter(title(), 'de');
            await wait(1000);
            return { saved: server.saves[0].Libraries[0].Rules[0].Language, status: $('#FieldLangWorkflowStatus').textContent };
        });
        assert.equal(result.saved, 'tr');
        assert.match(result.status, /later changes are not saved/);
    });

    test('AUDIT-016: a lost connection during the preview is not reported as a failed save', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            server.on['FieldLang/OriginalTitles/DryRun/Progress/'] = () => Promise.reject(response(502, ''));
            server.on['FieldLang/OriginalTitles/DryRun/Start'] = () => ({ Id: 'job', State: 'Running', Processed: 0, Total: 1 });
            await press('#btnOriginalTitleDryRun');
            await wait(10000);
            return { saves: server.saves.length, alerts: server.alerts };
        });
        assert.equal(result.saves, 1);
        assert.equal(result.alerts.length, 1);
        assert.match(result.alerts[0], /^The settings are saved/);
    });

    test('AUDIT-022: titles that could not be resumed are counted', async () => {
        const status = await inBrowser(displayTitles, async () => {
            await open();
            await preview([{ ItemId: 'id1', CurrentTitle: 'Edited', ProposedTitle: null, Reason: 'suspended', WouldChange: false, Suspended: true }]);
            $('[data-suspended-id]').checked = true;
            server.on['FieldLang/OriginalTitles/Resume'] = () => ({ Resumed: 0, Skipped: 1 });
            await press('#btnOriginalTitleResume');
            return $('#FieldLangWorkflowStatus').textContent;
        });
        assert.match(status, /1 could not be resumed/);
    });

    test('AUDIT-022: suspended titles can be selected and resumed', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            await preview([
                { ItemId: 'id1', CurrentTitle: 'Edited', ProposedTitle: null, Reason: 'suspended', WouldChange: false, Suspended: true },
                { ItemId: 'id2', CurrentTitle: 'Kept', ProposedTitle: null, Reason: 'locked', WouldChange: false, Suspended: false },
            ]);
            const offered = $$('[data-suspended-id]').map(i => i.getAttribute('data-suspended-id'));
            $('[data-suspended-id]').checked = true;
            server.on['FieldLang/OriginalTitles/Resume'] = () => ({ Resumed: 1, Skipped: 0 });
            await press('#btnOriginalTitleResume');
            return { offered, sent: server.requests.at(-1), status: $('#FieldLangWorkflowStatus').textContent };
        });
        assert.deepEqual(result.offered, ['id1']);
        assert.deepEqual(result.sent, { url: 'FieldLang/OriginalTitles/Resume', body: { ItemIds: ['id1'] } });
        assert.match(result.status, /^1 title/);
    });

    test('AUDIT-027: an invalid field in a closed library is shown', async () => {
        const result = await inBrowser(displayTitles, async () => {
            await open();
            await press('[data-add-language]');
            const details = $('details.fieldLangLib');
            details.open = false;
            await press('button[type=submit]');
            return { open: details.open, focused: document.activeElement.hasAttribute('data-source-language'), saves: server.saves.length };
        });
        assert.deepEqual(result, { open: true, focused: true, saves: 0 });
    });

    test('AUDIT-027: the Title language returns when display-title rules are switched off again', async () => {
        const result = await inBrowser(oneTitle, async () => {
            await open();
            const toggle = $('.fieldLangOriginalTitle[data-library="aaa1"]');
            toggle.click();
            const during = [title().value, title().disabled];
            toggle.click();
            return { during, after: [title().value, title().disabled] };
        });
        assert.deepEqual(result, { during: ['', true], after: ['tr', false] });
    });

    test('AUDIT-027: every control has a name of its own', async () => {
        const names = await inBrowser(oneTitle, async () => {
            await open();
            return $$('#FieldLangRules input[data-field], #FieldLangRules [data-lock-for]').map(input => input.getAttribute('aria-label'));
        });
        assert.ok(names.includes('Movies, Movie, Description language'));
        assert.ok(names.includes('lock: Movies, Movie, Description'));
        assert.equal(new Set(names).size, names.length);
    });

    test('AUDIT-027: the display-title rules of each library and type form a named group', async () => {
        const groups = await inBrowser(oneTitle, async () => {
            await open();
            return $$('.fieldLangLanguageRules').map(group => [group.getAttribute('role'), group.getAttribute('aria-label')]);
        });
        assert.ok(groups.length > 1);
        assert.ok(groups.every(([role]) => role === 'group'));
        assert.ok(groups.some(([, name]) => name === 'Movies, Movie, display-title rules'));
        assert.equal(new Set(groups.map(([, name]) => name)).size, groups.length);
    });

    test('AUDIT-029: the API key is not readable on the screen', async () => {
        const input = await inBrowser(oneTitle, async () => {
            await open();
            return { type: $('#txtTmdbApiKey').type, value: $('#txtTmdbApiKey').value };
        });
        assert.deepEqual(input, { type: 'password', value: 'KEY' });
    });

    test('of duplicate rules the page shows the one that the server uses', async () => {
        const shown = await inBrowser(settings(library('aaa1', 'Movies',
            rule('Movie', 'Name', ''), rule('Movie', 'Name', 'tr'), rule('Movie', 'Name', 'fr'))), async () => {
            await open();
            return title().value;
        });
        assert.equal(shown, 'tr');
    });

    test('titles and library names are shown as text, never as markup', async () => {
        const hostile = '"><img src=x onerror="window.injected=1">';
        const result = await inBrowser(displayTitles, `async () => {
            const hostile = ${JSON.stringify(hostile)};
            server.schema.Libraries[0].Name = hostile;
            await open();
            await preview([{ ItemId: hostile, CurrentTitle: hostile, ProposedTitle: hostile, Reason: hostile, WouldChange: true, Suspended: true }]);
            return { images: $$('#FieldLangConfigPage img').length, injected: window.injected, shown: $('.fieldLangLibName').textContent };
        }`);
        assert.deepEqual(result, { images: 0, shown: hostile });
    });
});
