import { expect, test, type Locator, type Page } from '@playwright/test';

// Only the variables below are read; declared here so the test needs no @types/node.
declare const process: { env: Record<string, string | undefined> };

/**
 * C12 (SPEC §14.9): the Console end to end against a running AppHost. `scripts/verify.sh e2e` creates a tenant whose
 * only aliases are `mock` and `local-fallback` (both MockProviders), so no request can reach a real provider.
 */
const adminKey = required('WEIR_E2E_ADMIN_KEY');
const tenantKey = required('WEIR_E2E_TENANT_KEY');
const tenantName = required('WEIR_E2E_TENANT_NAME');

function required(name: string): string {
  const value = process.env[name];
  if (value === undefined || value === '') {
    throw new Error(`${name} is not set. Run the smoke test with scripts/verify.sh e2e (AppHost running).`);
  }
  return value;
}

/** Sets a MockProvider's mode through the gateway's chaos endpoint (SPEC §14.4). */
async function setMode(page: Page, target: 'a' | 'b', mode: string): Promise<void> {
  const response = await page.request.post('/admin/chaos/mode', {
    headers: { Authorization: `Bearer ${adminKey}` },
    data: { mode, target },
  });
  expect(response.status(), `switching target ${target} to ${mode}`).toBe(204);
}

/**
 * One served `mock` request before the test. `mock`'s circuit breaker (SPEC §5.5) may be open: the test leaves one
 * failure on `mock` per run, and so may a script or a hand-run chaos session. Then the gateway answers 503
 * `upstream_circuit_open` with Retry-After = BreakSeconds; after that wait, this probe is the half-open trial call and
 * closes the circuit. It also keeps the test's own share of failures on `mock` at one in three calls, below the
 * breaker's FailureRatio (0.5), so back-to-back runs don't open it.
 *
 * Depends on `Weir:CircuitBreaker` in the gateway's appsettings.json (FailureRatio 0.5, MinimumThroughput 5,
 * SamplingSeconds 30, BreakSeconds 30) and on this test's timeout (60 s, hooks included). One run makes three calls to
 * `mock` (this probe, the served `mock` request, the failing first attempt of `local-fallback`), and only the last
 * one fails, so the breaker can open only at the very end of a run, never halfway. If those settings change:
 * - FailureRatio at or below 1/3 (or MinimumThroughput at or below 3 with it): back-to-back runs open the breaker
 *   again. Not red, but every next run waits BreakSeconds in this probe. Add a served `mock` call to lower the share.
 * - BreakSeconds above ~55 s: the wait plus the test no longer fit the 60 s timeout and the run fails with a timeout.
 *   Raise `timeout` in playwright.config.ts with it.
 * - Retry-After no longer equal to BreakSeconds: the second probe still meets an open circuit and fails ("probe").
 * Changing the test's own calls to `mock` changes the count above: recount the share.
 */
async function ensureMockServes(page: Page): Promise<void> {
  const probe = () =>
    page.request.post('/v1/chat/completions', {
      headers: { Authorization: `Bearer ${tenantKey}` },
      data: { model: 'mock', max_tokens: 16, messages: [{ role: 'user', content: 'Smoke test probe.' }] },
    });

  let response = await probe();
  if (response.status() === 503) {
    const body = (await response.json()) as { error?: { code?: string } };
    expect(body.error?.code, 'probe refused with 503').toBe('upstream_circuit_open');
    const retryAfter = Number(response.headers()['retry-after'] ?? '30');
    await page.waitForTimeout((retryAfter + 1) * 1000);
    response = await probe();
  }
  expect(response.status(), 'a mock request before the test').toBe(200);
}

// Both MockProviders start serving, whatever an earlier run or a script left behind, and end serving even when an
// assertion fails halfway.
test.beforeEach(async ({ page }) => {
  await setMode(page, 'a', 'ok');
  await setMode(page, 'b', 'ok');
  await ensureMockServes(page);
});

test.afterEach(async ({ page }) => {
  await setMode(page, 'a', 'ok');
  await setMode(page, 'b', 'ok');
});

/** Sends one chat completion as a client would, through the Console's origin, and returns what Weir says about it. */
async function sendChat(page: Page, alias: 'mock' | 'local-fallback'): Promise<Record<string, string>> {
  const response = await page.request.post('/v1/chat/completions', {
    headers: { Authorization: `Bearer ${tenantKey}` },
    data: { model: alias, max_tokens: 16, messages: [{ role: 'user', content: 'Write a haiku about rate limits.' }] },
  });
  expect(response.status(), `a ${alias} request`).toBe(200);
  const headers = response.headers();
  expect(headers['x-weir-request-id']).toMatch(/^[0-9a-f]{32}$/);
  return headers;
}

/** The Requests table's row for a request id (the Request cell carries the full id as its title). */
async function requestRow(page: Page, requestId: string | undefined): Promise<Locator> {
  const row = page.locator('tbody tr').filter({ has: page.locator(`[title="${requestId ?? ''}"]`) });
  // The table polls every 2 s; the row is written before the response returns.
  await expect(row).toHaveCount(1);
  return row;
}

/** A row's cell in the column whose header starts with `column`. */
async function cell(page: Page, row: Locator, column: string): Promise<Locator> {
  const index = await page
    .locator('thead th')
    .evaluateAll((headers, name) => headers.findIndex((th) => th.textContent.trim().startsWith(name)), column);
  expect(index, `column ${column}`).toBeGreaterThanOrEqual(0);
  return row.locator('td').nth(index);
}

test('Console smoke: a served request and a fallback each show up as a row on Requests', async ({ page, baseURL }) => {
  // The browser talks to the Console's origin only; the dev server forwards /v1 and /admin to the gateway.
  const consoleOrigin = new URL(baseURL ?? '').origin;
  const foreign: string[] = [];
  page.on('request', (request) => {
    if (new URL(request.url()).origin !== consoleOrigin) {
      foreign.push(request.url());
    }
  });

  await page.goto('/');
  await page.getByLabel('Admin key').fill(adminKey);
  await page.getByRole('button', { name: 'Open Console' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Requests' })).toBeVisible();

  // 1. A served request, and its row. The page stays open: the row arrives by polling.
  const served = await sendChat(page, 'mock');
  expect(served['x-weir-provider']).toBe('mock');
  expect(served['x-weir-attempts']).toBe('1');

  let row = await requestRow(page, served['x-weir-request-id']);
  await expect(await cell(page, row, 'Tenant')).toHaveText(tenantName);
  await expect(await cell(page, row, 'Alias')).toHaveText('mock');
  await expect(await cell(page, row, 'Outcome')).toHaveText('200');
  await expect(await cell(page, row, 'Provider')).toContainText('mock');
  await expect(await cell(page, row, 'Att.')).toHaveText('1');
  await expect(await cell(page, row, 'Fallback')).toHaveText('');

  // 2. mock fails, local-fallback falls back to mock-b. afterEach sets mock back to ok.
  await setMode(page, 'a', 'server_error');
  const fellBack = await sendChat(page, 'local-fallback');
  expect(fellBack['x-weir-provider']).toBe('mock-b');
  expect(fellBack['x-weir-attempts']).toBe('2');

  row = await requestRow(page, fellBack['x-weir-request-id']);
  await expect(await cell(page, row, 'Tenant')).toHaveText(tenantName);
  await expect(await cell(page, row, 'Alias')).toHaveText('local-fallback');
  await expect(await cell(page, row, 'Outcome')).toHaveText('200');
  await expect((await cell(page, row, 'Provider')).locator('.provider > span').first()).toHaveText('mock-b');
  await expect(await cell(page, row, 'Att.')).toHaveText('2');
  await expect(await cell(page, row, 'Fallback')).toHaveText('fallback');

  expect(foreign, 'requests to another origin').toEqual([]);
});
