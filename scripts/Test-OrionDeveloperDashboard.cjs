const assert = require('node:assert/strict')
const path = require('node:path')
const { chromium } = require(process.env.ORION_PLAYWRIGHT_MODULE ??
  path.join(__dirname, '../.orion-tools/browser/node_modules/playwright-core'))

async function main() {
  const base = process.env.ORION_DEVELOPER_SMOKE_URL
  const run = process.env.ORION_DEVELOPER_SMOKE_RUN
  const codexLocal = process.env.ORION_DEVELOPER_SMOKE_HARNESS === 'codex-local'
  assert(base && run && process.env.Orion__DashboardKey)
  const browser = await chromium.launch({
    executablePath: path.join(process.env['ProgramFiles(x86)'], 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
  })
  try {
    const page = await browser.newPage({ viewport: { width: 1200, height: 800 } })
    await page.goto(`${base}/#developer/tasks/${run}`)
    await page.getByLabel('Dashboard key').fill(process.env.Orion__DashboardKey)
    await page.getByRole('button', { name: 'Sign in' }).click()
    await page.getByRole('heading', { name: codexLocal ? 'Development · Codex Smoke' : 'Development · ORION' }).waitFor()
    await page.getByText('Manual Review Required', { exact: true }).first().waitFor()
    const patch = page.locator('details').filter({ has: page.locator('summary').getByText('Changed files and Git diff', { exact: true }) })
    await patch.getByText('+ORION_DEVELOPER_SMOKE_02', { exact: false }).waitFor()
    if (codexLocal) {
      await page.getByText('Codex Local · Codex CLI 0.172.0', { exact: true }).first().waitFor()
      await page.getByText(/\d+ calls · \d+ failures/).waitFor()
      await page.getByText('Codex activity', { exact: true }).waitFor()
      await page.getByText(/read_file.*README\.md.*lines 1–3.*exit 0/).waitFor()
      await page.getByText(/replace_text.*README\.md.*exit 0/).waitFor()
      const failedShell = page.locator('summary').filter({ hasText: /shell.*orion_smoke_missing_command.*exit 127/ })
      await failedShell.click()
      await page.locator('pre').filter({ hasText: /orion_smoke_missing_command: not found/ }).waitFor()
    } else {
      const independent = page.locator('details').filter({ has: page.locator('summary').getByText('Build, test and acceptance results', { exact: true }) })
      await independent.getByText('backend-build · Passed', { exact: true }).waitFor()
      await independent.getByText('frontend-build · Passed', { exact: true }).waitFor()
      await page.getByText('Candidate verification and repair', { exact: true }).waitFor()
    }
    const notes = codexLocal ? 'The captured patch adds the requested marker.'
      : 'The independently verified patch adds the requested README marker.'
    await page.getByText('Record manual review', { exact: true }).click()
    await page.getByLabel('Review notes').fill(notes)
    await page.getByRole('button', { name: 'Save review' }).click()
    await page.getByText('Manual review recorded.', { exact: true }).waitFor()
    await page.reload()
    await page.getByText(notes, { exact: false }).waitFor()
    if (!codexLocal) {
      await page.getByRole('link', { name: 'Benchmarks', exact: true }).click()
      await page.getByRole('button', { name: 'Run B01' }).waitFor()
      await page.getByLabel('Coding harness').selectOption('codex-hosted')
      await page.getByText('Hosted usage.', { exact: true }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Run B01' }).isDisabled(), true)
      await page.getByLabel('Coding harness').selectOption('codex-local')
      assert.equal(await page.getByLabel('Resource profile').inputValue(), 'codex-runtime')
      await page.getByLabel('Coding harness').selectOption('orion-native')
      await page.getByLabel('Resource profile').selectOption('extended')
      await page.getByRole('option', { name: /Extended.*100 turns.*8,192 output tokens/ }).waitFor({ state: 'attached' })
      assert.equal(await page.getByRole('button', { name: /^Run B0[1-6]$/ }).count(), 6)
    }
    await page.setViewportSize({ width: 390, height: 844 })
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true)
    await page.goto(`${base}/#system`)
    await page.getByText('GPU compute', { exact: true }).waitFor()
    await page.getByText('VRAM', { exact: true }).waitFor()
    await page.getByText('System memory', { exact: true }).waitFor()
    console.log('Authenticated Developer and System dashboard smoke checks passed.')
  } finally {
    await browser.close()
  }
}

main().catch(error => { console.error(error); process.exitCode = 1 })
