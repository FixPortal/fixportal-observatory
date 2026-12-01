import assert from 'node:assert/strict'
import { readdir, readFile } from 'node:fs/promises'
import path from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const read = relativePath => readFile(path.join(root, relativePath), 'utf8')

// Deploy-ordering and recovery invariants, re-homed here from the estate-shared
// workflow-hygiene checker, which dropped them when it became a generic asset.
// They guard the class written up as the ~25-minute production outage: the API
// deploy stops the ingest worker to run migrations, and anything that reorders
// the stop, or unwires the job that starts the worker again, passed every gate
// silently. The contract runs over the real workflow file, so the assertion and
// the thing asserted cannot drift apart.
function jobBlock(text, jobId) {
  const start = text.search(new RegExp(`^  ${jobId}:$`, 'm'))
  assert.notEqual(start, -1, `deploy.yml is missing the '${jobId}' job`)
  const rest = text.slice(start)
  const next = rest.slice(1).search(/^ {2}[A-Za-z_][\w-]*:$/m)
  return next === -1 ? rest : rest.slice(0, next + 1)
}

// Evaluates the real `$same_origin_request` map from the web image's nginx template the way
// nginx does (first matching row wins, `default` otherwise), so the admin-key rule is asserted
// against the shipped file rather than a copy of it.
function sameOriginDecision(template, request) {
  const map = /map\s+"([^"]+)"\s+\$same_origin_request\s*\{([^}]*)\}/.exec(template)
  assert.ok(map, 'nginx.conf.template must define the $same_origin_request map')
  const { method, site = '', origin = '', host = 'observatory.example' } = request
  const variables = {
    $request_method: method,
    $http_sec_fetch_site: site,
    $http_origin: origin,
    $http_host: host,
  }
  const input = map[1].replace(/\$\w+/g, name => {
    assert.ok(Object.hasOwn(variables, name), `the map key uses ${name}, which this test does not model`)
    return variables[name]
  })
  let fallback = '0'
  for (const row of map[2].split(';')) {
    const parts = /^\s*(?:"([^"]*)"|(\S+))\s+(\S+)\s*$/.exec(row)
    if (!parts) continue
    const pattern = parts[1] ?? parts[2]
    if (pattern === 'default') { fallback = parts[3]; continue }
    if (pattern.startsWith('~') && new RegExp(pattern.slice(1)).test(input)) { return parts[3] }
  }
  return fallback
}

test('the web proxy injects the admin key only for same-origin browsers or a bodyless read', async () => {
  const template = await read('src/AiObservatory.Web/nginx.conf.template')
  const host = 'observatory.example'
  const cases = [
    [{ method: 'POST', site: 'same-origin' }, '1'],
    // `none` is a user-typed navigation; the SPA never writes with it, so it may only carry reads.
    [{ method: 'POST', site: 'none' }, '0'],
    [{ method: 'GET', site: 'none' }, '1'],
    [{ method: 'POST', site: 'cross-site' }, '0'],
    [{ method: 'POST', origin: `https://${host}`, host }, '1'],
    [{ method: 'POST', origin: 'https://evil.example', host }, '0'],
    // A browser that sends no Origin or Sec-Fetch-Site (Firefox before 70 on a cross-site form POST)
    // is indistinguishable from a non-browser client, so the empty case may only carry reads.
    [{ method: 'POST' }, '0'],
    [{ method: 'PUT' }, '0'],
    [{ method: 'DELETE' }, '0'],
    [{ method: 'GET' }, '1'],
    [{ method: 'HEAD' }, '1'],
    [{ method: 'GET', site: 'cross-site' }, '0'],
  ]
  for (const [request, expected] of cases) {
    assert.equal(sameOriginDecision(template, request), expected, JSON.stringify(request))
  }
})

// DNS rebinding: a page at http://attacker:4173 re-resolved to loopback is same-origin with the
// proxy and matches the key rules, so the Host itself must be refused, not just the key withheld.
test('the web proxy refuses every Host it is not configured to serve', async () => {
  const template = await read('src/AiObservatory.Web/nginx.conf.template')
  const dockerfile = await read('src/AiObservatory.Web/Dockerfile')
  const servers = [...template.matchAll(/^server\s*\{([\s\S]*?)^\}/gm)].map(m => m[1])
  assert.equal(servers.length, 2, 'expected one catch-all server and one real server')
  const catchAll = servers.find(s => /listen\s+80\s+default_server/.test(s))
  assert.ok(catchAll, 'a `listen 80 default_server` block must catch every unknown Host')
  assert.match(catchAll, /return\s+444\s*;/)
  const real = servers.find(s => s !== catchAll)
  assert.match(real, /server_name\s+\$\{OBSERVATORY_ALLOWED_HOSTS\}\s*;/)
  assert.doesNotMatch(real, /default_server/)
  assert.match(dockerfile, /NGINX_ENVSUBST_FILTER="[^"]*ALLOWED_HOSTS/)
  assert.match(dockerfile, /OBSERVATORY_ALLOWED_HOSTS="localhost 127\.0\.0\.1"/)
})

test('deploy-ingest deploys only after the API deploy', async () => {
  const ingest = jobBlock(await read('.github/workflows/deploy.yml'), 'deploy-ingest')
  // The API deploy stops the ingest worker for its migrations; deploying the worker
  // without that ordering races new worker code against a migration in flight.
  assert.ok(
    /^ {4}needs:[^\n]*\bdeploy-api\b/m.test(ingest) || /^ {4}needs:\s*\r?\n\s+-\s*deploy-api\b/m.test(ingest),
    "deploy-ingest must declare `needs: deploy-api` -- the API deploy stops the ingest worker for its migrations, and an unsequenced ingest deploy races them",
  )
})

test('the ingest worker is stopped before the API package is deployed', async () => {
  const api = jobBlock(await read('.github/workflows/deploy.yml'), 'deploy-api')
  const stop = api.indexOf('az webapp stop')
  const publish = api.indexOf('azure/webapps-deploy')
  assert.notEqual(stop, -1, 'deploy-api no longer stops the ingest worker before running API migrations')
  assert.notEqual(publish, -1, 'deploy-api no longer deploys via azure/webapps-deploy')
  assert.ok(stop < publish, 'az webapp stop must precede azure/webapps-deploy -- migrating under a live worker is the outage class this ordering exists to prevent')
})

test('ensure-ingest-running is wired with always()', async () => {
  const ensure = jobBlock(await read('.github/workflows/deploy.yml'), 'ensure-ingest-running')
  // Without always() the job is SKIPPED when either deploy fails, leaving the worker
  // stopped by the API deploy's migration step -- a green-looking failed deploy and
  // a silently dead worker. always() is what restarts it in the failure lane too.
  assert.match(ensure, /^ {4}if:.*\balways\(\)/m, "ensure-ingest-running must carry `always()` in its `if:` -- without it a failed deploy skips the restart and leaves the ingest worker stopped")
})

function stepBlock(text, name) {
  const start = text.indexOf(`- name: ${name}`)
  assert.notEqual(start, -1, `missing the '${name}' step`)
  const rest = text.slice(start + 1)
  const next = rest.search(/^ {6}- |^ {2}[A-Za-z_][\w-]*:$/m)
  return next === -1 ? rest : rest.slice(0, next)
}

// A job's steps as separate blocks with whole-line comments removed, so a commented-out line can
// never satisfy an assertion.
function jobSteps(text, jobId) {
  const job = jobBlock(text, jobId).replace(/^\s*#.*$/gm, '')
  return job.split(/^ {6}(?=- )/m).slice(1)
}

// An unresolved Key Vault reference found after `az webapp stop` leaves production down.
test('the IDE Key Vault reference is proven Resolved before ingest is stopped', async () => {
  const steps = jobSteps(await read('.github/workflows/deploy.yml'), 'deploy-api')
  const verify = steps.findIndex(step => step.includes('/config/configreferences/appsettings/OBSERVATORY_IDE_API_KEY'))
  const stop = steps.findIndex(step => step.includes('az webapp stop'))
  assert.notEqual(verify, -1, 'deploy-api must check the OBSERVATORY_IDE_API_KEY Key Vault reference status')
  assert.notEqual(stop, -1, 'deploy-api no longer stops the ingest worker')
  assert.ok(verify < stop, 'the Key Vault check must run before anything is stopped')
  assert.match(
    steps[verify],
    /if \[ "\$reference_status" != "Resolved" \]; then(?:(?!\bfi\b)[\s\S])*?\n\s+exit 1\r?\n\s+fi\b/,
    'the step must exit 1 unless the reference status is Resolved',
  )
  assert.doesNotMatch(steps[verify], /continue-on-error|\n\s+if:/, 'the check must not be skippable')
})

// These are baked into the SPA at build time; a missing one shipped "Couldn't reach the API" and
// "session expired" outages with a green deploy.
test('the production web build is given the API base and the Entra settings', async () => {
  const build = jobSteps(await read('.github/workflows/deploy.yml'), 'deploy-web')
    .find(step => /^- run: npm run build\r?$/m.test(step))
  assert.ok(build, 'deploy-web must run `npm run build`')
  for (const name of ['VITE_API_BASE', 'VITE_AAD_CLIENT_ID', 'VITE_AAD_TENANT_ID', 'VITE_AAD_API_SCOPE']) {
    assert.match(build, new RegExp(`^ {10}${name}: (?!['"]{2}\\s*$)\\S+`, 'm'), `the build step env needs a non-empty ${name}`)
  }
})

async function sourceText(...projects) {
  const texts = []
  for (const project of projects) {
    const directory = path.join(root, 'src', project)
    for (const entry of await readdir(directory, { recursive: true, withFileTypes: true })) {
      const file = path.join(entry.parentPath, entry.name)
      if (!entry.isFile() || !entry.name.endsWith('.cs') || /[\\/](bin|obj)[\\/]/.test(file)) continue
      texts.push((await readFile(file, 'utf8')).replace(/^\s*\/\/.*$/gm, ''))
    }
  }
  return texts.join('\n')
}

const bicepSettingNames = bicep => [...bicep.matchAll(/\{\s*name:\s*'([A-Za-z0-9_]+)'\s*,\s*value:/g)].map(m => m[1])

// Consumed by Microsoft.Identity.Web from the "AzureAd" section rather than by name in this code.
const librarySettings = new Set(['AzureAd__Instance', 'AzureAd__TenantId'])
// Set by the template and read by nothing; docs/content/configuration.md records it.
const unreadSettings = new Set(['GOOGLE_BILLING_ACCOUNT_ID'])

function assertSettingIsRead(name, source) {
  if (librarySettings.has(name) || unreadSettings.has(name)) return
  const [section, property] = name.split('__')
  if (property === undefined) {
    assert.ok(source.includes(`"${name}"`) || source.includes(`"${name}:`), `Bicep sets ${name}, which no code reads`)
    return
  }
  assert.ok(
    source.includes(`"${section}:${property}"`)
      || (source.includes(`SectionName = "${section}"`) && new RegExp(`\\b${property}\\b`).test(source)),
    `Bicep sets ${name}, which no code reads`,
  )
}

// Nothing else ties the template's names to the code: a rename on either side deploys cleanly and
// fails at production boot, or silently turns a feature off.
test('every app setting the templates set is one the code reads, and the required ones are set', async () => {
  const apps = [
    {
      template: 'infra/modules/appservice.bicep',
      source: await sourceText('AiObservatory.Api', 'AiObservatory.Data'),
      required: ['DB_CONNECTION', 'OBSERVATORY_API_KEY', 'OBSERVATORY_READONLY_API_KEY', 'OBSERVATORY_IDE_API_KEY',
        'SWA_ORIGIN', 'AzureAd__TenantId', 'AzureAd__ClientId', 'OBSERVATORY_DEMO_MODE'],
    },
    {
      template: 'infra/modules/ingest.bicep',
      source: await sourceText('AiObservatory.Ingest', 'AiObservatory.Data'),
      required: ['DB_CONNECTION', 'GITHUB_TOKEN', 'Ingest__GitHubRepoAllowlist'],
    },
  ]
  for (const { template, source, required } of apps) {
    const names = bicepSettingNames(await read(template))
    for (const name of required) assert.ok(names.includes(name), `${template} no longer sets ${name}`)
    for (const name of names) assertSettingIsRead(name, source)
  }
})

test('the ingest health check path is the one the worker serves', async () => {
  const configured = /^\s*healthCheckPath: '([^']+)'/m.exec(await read('infra/modules/ingest.bicep'))
  assert.ok(configured, 'ingest.bicep must set healthCheckPath; App Service kills a worker it cannot probe')
  assert.ok(
    (await read('src/AiObservatory.Ingest/Program.cs')).includes(`MapGet("${configured[1]}"`),
    `the ingest worker does not serve ${configured[1]}`,
  )
})

// The previous build answers an unauthenticated /api call with the same 401 as the new one, so
// only the build's own commit identity proves the deployed package is the one serving.
test('the API probe waits until the deployed build reports this commit', async () => {
  for (const workflow of ['deploy.yml', 'deploy-demo.yml']) {
    const probe = stepBlock(await read(`.github/workflows/${workflow}`), 'Verify the API is serving')
    assert.match(probe, /EXPECTED_SHA: \$\{\{ github\.sha \}\}/, `${workflow}: the probe must be told the commit it deploys`)
    assert.match(probe, /\/version/, `${workflow}: the probe must read the build identity endpoint`)
    assert.match(probe, /"\$EXPECTED_SHA"/, `${workflow}: the probe must compare the served commit with the deployed one`)
    assert.doesNotMatch(probe, /401\)/, `${workflow}: a 401 is served by the old build too and proves nothing`)
    assert.match(probe, /deadline=/, `${workflow}: the probe must stay bounded by a deadline`)
    assert.doesNotMatch(probe, /X-Observatory-Key|secrets\./, `${workflow}: the probe must not carry an API key`)
  }
})

// The deploy workflows are NORMAL by decision (workflow edits are asserted by the review-policy
// guard instead), so the policy's own commentary must not describe them as high-risk paths.
test('the review policy keeps the deploy workflows NORMAL and does not call them high-risk', async () => {
  const policy = JSON.parse(await read('.claude/review-policy.json'))
  for (const workflow of ['deploy.yml', 'deploy-demo.yml']) {
    assert.ok(!policy.high.includes(`.github/workflows/${workflow}`), `${workflow} must stay out of the high list`)
    const naming = policy.$comment.filter(line => line.includes(workflow) && !/\bNORMAL\b/.test(line))
    assert.deepEqual(naming, [], `the policy comment names ${workflow} without saying it is NORMAL`)
  }
})

test('both deploy entry points acquire the production lock without re-entering it', async () => {
  const ci = await read('.github/workflows/ci.yml')
  const deploy = await read('.github/workflows/deploy.yml')
  const caller = jobBlock(ci, 'deploy')
  assert.match(caller, /concurrency:\s*\r?\n\s+group: deploy-production\s*\r?\n\s+cancel-in-progress: false/)
  assert.match(caller, /if: github.event_name == 'push' && github.ref == 'refs\/heads\/main'/)
  assert.match(caller, /uses: \.\/\.github\/workflows\/deploy.yml/)
  assert.match(deploy, /group: \$\{\{ github.event_name == 'workflow_dispatch' && 'deploy-production' \|\| format\('deploy-called-\{0\}', github.run_id\) \}\}/)
  assert.match(deploy, /^  cancel-in-progress: false$/m)
  assert.match(ci, /^  cancel-in-progress: false$/m)
})
