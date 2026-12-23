import { test, expect, Page } from '@playwright/test';
import path from 'path';
import { DeploymentTargetPage } from '../pages/DeploymentTargetPage';
import { SitePage } from '../pages/SitePage';

/**
 * Deploys a site through the backoffice to the Docker Git server (Gitea) in Testing/Git and checks what is on the
 * branch. Skipped unless that server is running and the test site has the Git deployer installed
 * (setup-local-instance.ps1 -IncludeAllExtensions). See Testing.md, "Git deployer".
 */
const gitUrl = (process.env.XSTATIC_GIT_URL || 'http://localhost:3300').replace(/\/$/, '');
const username = 'xstest';
const password = 'xstestpw';
const branch = 'main';

async function gitServerIsRunning(): Promise<boolean> {
    try {
        return (await fetch(`${gitUrl}/api/v1/version`, { signal: AbortSignal.timeout(2000) })).ok;
    } catch {
        return false;
    }
}

/** Calls Gitea's API as the test user, failing the test on an error status. */
async function api(method: string, apiPath: string, body?: unknown) {
    const response = await fetch(`${gitUrl}/api/v1${apiPath}`, {
        method,
        headers: {
            Authorization: `Basic ${Buffer.from(`${username}:${password}`).toString('base64')}`,
            'Content-Type': 'application/json',
        },
        body: body === undefined ? undefined : JSON.stringify(body),
    });
    const text = await response.text();
    expect(response.ok, `${method} ${apiPath} -> ${response.status} ${text}`).toBe(true);
    return text ? JSON.parse(text) : undefined;
}

test.describe.serial('Git deploy', () => {
    // Each test generates and deploys the whole site, which can take longer than the default 30 seconds.
    test.describe.configure({ timeout: 180_000 });

    const runId = process.env.TEST_RUN_ID || 'local';
    const siteName = `Git Site ${runId}`;
    const targetName = `Git Target ${runId}`;
    // A retry on CI runs the whole group again, so each attempt gets its own repository.
    const repoName = `site-${runId}-${Date.now()}`;
    const repo = `/repos/${username}/${repoName}`;
    let gitDeployerInstalled = false;
    let repoCreated = false;

    const files = async (): Promise<string[]> => {
        const tree = await api('GET', `${repo}/git/trees/${branch}?recursive=true&per_page=1000`);
        expect(tree.truncated, 'the whole tree is listed').toBe(false);
        return tree.tree.filter((e: { type: string }) => e.type === 'blob').map((e: { path: string }) => e.path);
    };
    const read = async (file: string): Promise<string> =>
        Buffer.from((await api('GET', `${repo}/contents/${file}?ref=${branch}`)).content, 'base64').toString('utf8');
    const commits = async (): Promise<{ sha: string; commit: { message: string; author: { email: string } } }[]> =>
        await api('GET', `${repo}/commits?sha=${branch}&limit=50`);

    /** Commits a file straight to the server, as someone else working on the branch would. */
    const commitFile = async (file: string, content: string, message: string) => {
        const existing = (await files()).includes(file) ? await api('GET', `${repo}/contents/${file}?ref=${branch}`) : undefined;
        const result = await api(existing ? 'PUT' : 'POST', `${repo}/contents/${file}`, {
            branch,
            message,
            content: Buffer.from(content).toString('base64'),
            sha: existing?.sha,
        });
        return result.commit.sha as string;
    };

    const generate = async (sites: SitePage) => {
        const generated = await sites.generateAndWait(siteName);
        expect(generated.results.filter(r => r.type === 'Page' && !r.wasSuccessful), 'failed pages').toEqual([]);
    };

    const openSites = async (page: Page) => {
        const sites = new SitePage(page);
        await sites.goto();
        return sites;
    };

    test.beforeAll(async () => {
        test.skip(!(await gitServerIsRunning()), `No Git server on ${gitUrl}. Start it with: docker compose -f Testing/Git/docker-compose.yml up -d --wait`);
    });

    test('Set up a Git deployment target and a site that uses it', async ({ page }) => {
        const targets = new DeploymentTargetPage(page);
        await targets.goto();
        await page.getByRole('button', { name: 'Manually Configure New' }).click();
        const deployerSelect = page.getByLabel('Field for Deployer *');
        // The options load after the form opens. File System is always installed, so once it's listed the rest are too.
        await expect(deployerSelect.locator('option', { hasText: 'File System' })).toBeAttached();
        const deployerOptions = await deployerSelect.locator('option').allTextContents();
        await page.getByRole('button', { name: 'Cancel' }).click();
        gitDeployerInstalled = deployerOptions.some(o => /^\s*git\s*$/i.test(o));
        test.skip(!gitDeployerInstalled, 'The Git deployer is not installed in this test site (setup-local-instance.ps1 -IncludeAllExtensions).');

        // A repository that already has a file xStatic doesn't generate, in a folder it doesn't generate either.
        await api('POST', '/user/repos', { name: repoName, private: true, auto_init: true, default_branch: branch });
        repoCreated = true;
        await commitFile('docs/notes.md', 'Notes kept by hand', 'Add notes');

        // Deploy with an access token, as GitHub requires.
        const token = await api('POST', `/users/${username}/tokens`, { name: repoName, scopes: ['write:repository'] });

        await targets.create(targetName, 'git', {
            'Remote URL': `${gitUrl}/${username}/${repoName}.git`,
            Email: 'deploy@example.com',
            Username: username,
            Password: token.sha1,
            Branch: branch,
        });
        await targets.verifyExists(targetName, 'git');

        const sites = await openSites(page);
        await sites.create(siteName, 'Home', 'HTML Website', targetName, ['/css']);
        await sites.verifyExists(siteName, 'HTML Website');
    });

    test('The first deploy adds the site to the branch and keeps the files already there', async ({ page }) => {
        test.skip(!gitDeployerInstalled, 'The Git deployer is not installed in this test site, so no Git site was set up.');
        const before = await commits();

        const sites = await openSites(page);
        await generate(sites);
        const result = await (await sites.deployAndWait(siteName)).json();
        expect(result.wasSuccessful, result.message).toBe(true);

        const deployed = await files();
        expect(deployed).toEqual(expect.arrayContaining(['index.html', 'css/index.css', 'README.md', 'docs/notes.md']));
        expect(await read('index.html')).toContain('<html');
        expect(await read('docs/notes.md')).toBe('Notes kept by hand');

        const after = await commits();
        expect(after.slice(1).map(c => c.sha), 'one commit is added on top of the existing history').toEqual(before.map(c => c.sha));
        expect(after[0].commit.message).toContain('xStatic build');
        expect(after[0].commit.author.email).toBe('deploy@example.com');
    });

    // Issue #185: the deployer's own copy of the repository was behind the remote, so the push was rejected.
    test('Deploying after someone else pushed to the branch succeeds and keeps their commits', async ({ page }) => {
        test.skip(!gitDeployerInstalled, 'The Git deployer is not installed in this test site, so no Git site was set up.');

        await commitFile('index.html', 'edited by hand', 'Edit the home page');
        await commitFile('deleted-page.html', 'no longer in the site', 'Add a page that is not in the site');
        // GitHub Pages commits this itself when a custom domain is set.
        const theirs = await commitFile('CNAME', 'www.example.com', 'Create CNAME');

        const sites = await openSites(page);
        await sites.clean(siteName);
        await generate(sites);
        const result = await (await sites.deployAndWait(siteName)).json();
        expect(result.wasSuccessful, result.message).toBe(true);

        const deployed = await files();
        expect(deployed).toEqual(expect.arrayContaining(['index.html', 'css/index.css']));
        expect(deployed, 'files that are not in the site are removed').not.toContain('deleted-page.html');
        expect(await read('index.html'), 'the generated home page replaces the edited one').toContain('<html');
        expect(await read('CNAME'), 'the custom domain is kept').toBe('www.example.com');

        const history = await commits();
        expect(history[1].sha, 'the deploy is one commit on top of theirs').toBe(theirs);
    });

    test('A push the server refuses is reported as a failed deploy', async ({ page }) => {
        test.skip(!gitDeployerInstalled, 'The Git deployer is not installed in this test site, so no Git site was set up.');

        // Something to deploy, on a branch nobody may push to.
        const head = await commitFile('index.html', 'edited by hand again', 'Edit the home page again');
        await api('POST', `${repo}/branch_protections`, { rule_name: branch, enable_push: false });

        const sites = await openSites(page);
        const result = await (await sites.deployAndWait(siteName)).json();
        expect(result.wasSuccessful, 'the deploy is reported as failed').toBe(false);
        expect(result.message).toContain('Error deploying site using Git');
        await expect(page.locator('uui-toast-notification').filter({ hasText: 'Deployment failed' })).toBeVisible({ timeout: 30000 });
        expect((await commits())[0].sha, 'the branch is unchanged').toBe(head);

        // Once pushing is allowed again, the same site deploys.
        await api('DELETE', `${repo}/branch_protections/${branch}`);
        await sites.goto();
        const retried = await (await sites.deployAndWait(siteName)).json();
        expect(retried.wasSuccessful, retried.message).toBe(true);
        expect(await read('index.html')).toContain('<html');
    });

    test.afterAll(async ({ browser, baseURL }) => {
        if (!gitDeployerInstalled) return;

        const page = await browser.newPage({
            storageState: path.join(__dirname, '..', 'playwright/.auth/user.json'),
            baseURL,
            ignoreHTTPSErrors: true,
        });
        try {
            const sites = await openSites(page);
            await sites.delete(siteName);

            const targets = new DeploymentTargetPage(page);
            await targets.goto();
            await targets.delete(targetName);
        } finally {
            await page.close();
            if (repoCreated) {
                await api('DELETE', repo);
                await api('DELETE', `/users/${username}/tokens/${repoName}`);
            }
        }
    });
});
