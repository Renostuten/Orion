import { useEffect, useState, type FormEvent } from 'react'
import { Badge, Empty, ErrorBox, Pagination, Panel } from './App'
import { api, date, duration, useData, type Page, type Status } from './api'

type Model = { name: string; quantization: string | null; digest: string | null }
const harnessNames = { 'orion-native': 'ORION Native', 'codex-local': 'Codex Local', 'codex-hosted': 'Codex Hosted' }
type Harness = keyof typeof harnessNames
type Filters = { model?: string; harness?: string; agent?: string; profile?: string; definitionVersion?: string }
type Task = { id: string; name: string; description: string; difficulty: string; timeoutSeconds: number; acceptance: string[]; expected: string }
type Profile = { id: string; name: string; contextLength: number; limits: { turns: number; outputTokens: number } }
type Catalog = {
  enabled: boolean; benchmarkAvailable: boolean; models: Model[]; repositories: { id: string; name: string }[];
  tasks: Task[]; commit: string; version: string; profiles: Profile[]; codexLocalModels?: Model[];
  codex?: { version: string | null; localBlocker: string | null; hostedBlocker: string | null;
    hostedModel: string | null; hostedAuthentication: string | null; localContextWindow: number | null };
}
type Outcome = 'Passed' | 'PartiallyPassed' | 'Failed' | 'TimedOut' | 'Cancelled' | 'InfrastructureError' | 'ManualReviewRequired'
type Spec = {
  repository: string; commit: string; model: Model; agent: string; inferenceProvider: string; images: { agent: string; evaluator: string };
  benchmark: Task | null; definitionVersion: string | null; definitionDigest: string | null; batchId: string | null; readOnly?: boolean;
  profile?: string | null; harness?: Harness | null;
  inference: { contextLength: number; outputTokens: number; temperature: number; seed: number; think: boolean } | null;
  codex?: { version: string; protocol: string; authentication: string; hostedUsageConfirmed: boolean; contextWindow: number | null } | null;
  limits: { cpus: number; memoryMiB: number; workspaceMiB: number; pids: number; turns: number }; verification: string[];
}
type Summary = {
  files: number | null; totalTokens: number | null; checksPassed: number; checksTotal: number;
  peakVramMiB: number | null; peakSandboxMemoryBytes: number | null; agent?: string | null; verificationSkippedReason?: string | null;
}
type Run = {
  id: string; name: string; status: Status; phase: string | null; queuedAt: string; startedAt: string | null; finishedAt: string | null;
  executionDurationMs: number | null; timeoutSeconds: number; cancelRequested: boolean; error: string | null;
  spec: Spec; summary: Summary | null; outcome: Outcome | null;
}
type Check = { name: string; passed: boolean; exitCode: number | null; output: string }
type CodexToolActivity = {
  call: number; name: string; command: string | null; path: string | null; startLine: number | null; endLine: number | null;
  recentIdenticalCalls: number; exitCode: number | null; durationMs: number | null; stdout: string | null;
  stderr: string | null; failure: string | null; responseTruncated: boolean; previewTruncated: boolean;
}
type CodexActivity = {
  sequence: number; elapsedMs: number; kind: string; text: string | null; tool: CodexToolActivity | null;
}
type Result = {
  output: string | null; changes: { files: string[]; prohibited: string[]; diff: string; diffTruncated: boolean } | null;
  checks: Check[] | null;
  inputTokens: number | null; outputTokens: number | null; totalTokens: number | null; tokensPerSecond: number | null;
  peakVramMiB: number | null; peakSandboxMemoryBytes: number | null; gpu: string | null; gpuTotalMiB: number | null;
  ollamaVersion: string | null; actualContextLength: number | null; reviewReason: string | null;
  agent?: string | null; codingTermination?: string | null; verificationSkippedReason?: string | null;
  coding?: {
    turn: number; remainingTurns: number; reservedTurns: number; estimatedPromptTokens: number | null;
    reportedPromptTokens: number | null; contextUtilization: number | null; compactions: number;
    omittedRounds: number; generationLimitHits: number; toolFailures: number; repairAttempts: number; measuredTurn?: number | null;
    rejectedToolBatches?: number;
  } | null;
  codingVerification?: { attempt: number; status: string; checks: Check[] }[] | null;
  codex?: { toolCalls: number; toolFailures: number; cachedInputTokens: number | null;
    reasoningOutputTokens: number | null; reportedContextWindow: number | null; reportedModel: string | null;
    reasoningEffort: string | null; serviceTier: string | null; elapsedMs?: number | null;
    truncatedToolResponses?: number; activity?: CodexActivity[] | null; omittedActivity?: number;
    workspace?: { afterToolCall: number; changedFiles: number | null; unchangedSamples: number } | null } | null;
  processorArchitecture: string | null; logicalProcessors: number | null; hostMemoryBytes: number | null;
  review: { outcome: Outcome; notes: string; timestamp: string } | null;
}
type RunDetail = { run: Run; instructions: string; result: Result | null; logs: { timestamp: string; message: string; level: string }[] }
type Comparison = {
  key: string; id: string; name: string; commit: string; definitionVersion: string; definitionDigest: string; agent: string;
  profile?: string | null; harness: Harness; inferenceProvider: string; outputTokens: number | null; turns: number | null;
  contextLength: number | null; actualContextLength: number | null; gpu: string | null; ollamaVersion: string | null; timeoutSeconds: number;
  models: { model: Model; attempts: number; passed: number; partial: number; failed: number; review: number; other: number;
    completionRate: number; averageDurationMs: number | null; averageTokens: number | null; averageFiles: number | null;
    peakVramMiB: number | null; peakSandboxMemoryBytes: number | null; checksPassed: number; checksTotal: number }[];
}

const number = (value?: number | null) => value?.toLocaleString('en-AU', { maximumFractionDigits: 1 }) ?? 'Unavailable'
const memory = (value: number | null | undefined, divisor: number) => value == null ? 'Unavailable' : `${(value / divisor).toFixed(2)} GiB`
const spaced = (value: string) => value.replace(/([a-z])([A-Z])/g, '$1 $2')
const isActive = (run: Run) => run.status === 'Queued' || run.status === 'Running'
const profileName = (profile?: string | null) => profile === 'codex-runtime' ? 'Codex CLI' :
  profile ? profile[0].toUpperCase() + profile.slice(1) : 'Legacy profile'
const harnessName = (harness?: Harness | null) => harnessNames[harness ?? 'orion-native']
const authName = (auth?: string | null) => auth === 'chatgpt' ? 'ChatGPT sign-in' : auth === 'api-key' ? 'API key' : 'No provider credentials'

export function DeveloperPage({ version, view, selected, notify }: { version: number; view?: string; selected?: string; notify: (msg: string) => void }) {
  const isBenchmark = view === 'benchmarks'
  const path = isBenchmark ? 'developer/benchmarks' : 'developer/tasks'
  const catalog = useData<Catalog>('/developer/catalog', 0, 30_000)
  const [filters, setFilters] = useState<Filters>({})
  const query = isBenchmark ? new URLSearchParams(Object.entries(filters).filter(([, value]) => value)).toString() : ''
  return <div className="page-content">
    <nav className="developer-tabs" aria-label="Developer views">
      <a className={`button ${isBenchmark ? 'secondary' : 'primary'}`} href="#developer/tasks" aria-current={!isBenchmark ? 'page' : undefined}>Development tasks</a>
      <a className={`button ${isBenchmark ? 'primary' : 'secondary'}`} href="#developer/benchmarks" aria-current={isBenchmark ? 'page' : undefined}>Benchmarks</a>
    </nav>
    <ErrorBox error={catalog?.error}/>
    {selected ? <Inspection key={selected} id={selected} version={version} path={path} notify={notify}/> :
      catalog?.data && <QueueForm key={path} catalog={catalog.data} benchmark={isBenchmark} path={path} notify={notify}/>}
    {isBenchmark && !selected && <BenchmarkFilters apply={setFilters}/>}
    <History key={`${path}/${query}`} version={version} benchmark={isBenchmark} path={path} query={query}/>
    {isBenchmark && !selected && <Compare version={version} query={query}/>}
  </div>
}

function QueueForm({ catalog, benchmark, path, notify }: {
  catalog: Catalog; benchmark: boolean; path: string; notify: (msg: string) => void
}) {
  const [selectedModel, setSelectedModel] = useState('')
  const [selectedRepo, setSelectedRepo] = useState('')
  const [selectedProfile, setSelectedProfile] = useState('standard')
  const [harness, setHarness] = useState<Harness>('orion-native')
  const [hostedUsageConfirmed, setHostedUsageConfirmed] = useState(false)
  const [commit, setCommit] = useState('')
  const [instructions, setInstructions] = useState('')
  const [readOnly, setReadOnly] = useState(false)
  const [timeout, setTimeoutSeconds] = useState(900)
  const [working, setWorking] = useState(false)
  const [error, setError] = useState('')
  const native = harness === 'orion-native'
  const hosted = harness === 'codex-hosted'
  const localModels = native ? catalog.models : catalog.codexLocalModels ?? []
  const model = hosted ? catalog.codex?.hostedModel ?? '' :
    localModels.some(m => m.name === selectedModel) ? selectedModel : localModels[0]?.name ?? ''
  const repository = catalog.repositories.some(r => r.id === selectedRepo) ? selectedRepo : catalog.repositories[0]?.id ?? ''
  const profile = catalog.profiles.find(p => p.id === selectedProfile) ?? catalog.profiles[0]
  const profileId = native ? profile?.id : 'codex-runtime'
  const blocker = native ? null : !catalog.codex ? 'Codex CLI is unavailable.' :
    hosted ? catalog.codex.hostedBlocker : catalog.codex.localBlocker
  const disabled = working || !catalog.enabled || !model || !!blocker || (hosted && !hostedUsageConfirmed) ||
    (benchmark ? !catalog.benchmarkAvailable || !profileId : !repository)

  async function start(id?: string) {
    if (disabled) return
    setWorking(true)
    setError('')
    const selection = { harness, model, hostedUsageConfirmed: hosted && hostedUsageConfirmed }
    setHostedUsageConfirmed(false)
    try {
      const { ids } = await api<{ ids: string[] }>('/developer/runs', 'POST',
        id ? { ...selection, benchmark: id, profile: profileId } : { ...selection, repository, commit, instructions, timeoutSeconds: timeout, readOnly })
      notify(ids.length === 1 ? 'Execution queued.' : `${ids.length} benchmark attempts queued.`)
      window.location.hash = `${path}/${ids[0]}`
    } catch (err) { setError((err as Error).message) }
    finally { setWorking(false) }
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    void start()
  }

  const harnessPicker = <label className="field">Coding harness<select value={harness} onChange={event => {
    setHarness(event.target.value as Harness)
    setHostedUsageConfirmed(false)
    setError('')
  }}>
    {Object.entries(harnessNames).map(([id, label]) => <option key={id} value={id}>{label}</option>)}
  </select></label>

  const models = hosted ? <label className="field">Hosted model<input readOnly value={model} placeholder="Configure a hosted model"/></label> :
    <label className="field">Local model<select value={model} onChange={event => setSelectedModel(event.target.value)}>
    {!localModels.length && <option value="">No compatible installed model</option>}
    {localModels.map(m => <option key={m.name} value={m.name}>{m.name}{m.quantization ? ` · ${m.quantization}` : ''}</option>)}
  </select></label>
  const status = !native && <>
    {blocker ? <ErrorBox error={blocker}/> : <p>{`Codex CLI ${catalog.codex?.version ?? ''} · ${hosted ? authName(catalog.codex?.hostedAuthentication) : 'Loopback Ollama · No provider credentials'}`}</p>}
    {hosted && <div className="developer-hosted">
      <p><strong>Hosted usage.</strong> Running {model || 'the configured OpenAI model'} uses your Codex allowance or OpenAI API credits. A suite queues {catalog.tasks.length} sequential executions.</p>
      <label><input type="checkbox" checked={hostedUsageConfirmed} disabled={!!blocker}
        onChange={event => setHostedUsageConfirmed(event.target.checked)}/> I approve hosted usage for the execution or suite I start.</label>
    </div>}
  </>

  return <Panel title={benchmark ? 'Benchmark suite' : 'Create a development task'} subtitle={benchmark ?
    `Definition ${catalog.version} · ${catalog.commit.slice(0, 12)}` : undefined}>
    {!catalog.enabled && <Empty>Enable the isolated developer runner in the local configuration to start executions.</Empty>}
    {benchmark ? <div className="automation-form">
      <div className="developer-actions">{harnessPicker}{models}
        <label className="field">Resource profile<select value={profileId ?? ''} onChange={event => setSelectedProfile(event.target.value)}>
          {native ? catalog.profiles.map(p => <option key={p.id} value={p.id}>{p.name} · {p.limits.turns} turns · {number(p.limits.outputTokens)} output tokens per turn</option>) :
            <option value="codex-runtime">Codex CLI</option>}
        </select></label>
        <button className="button primary" disabled={disabled} onClick={() => void start('suite')}>Run suite sequentially</button>
      </div>
      {status}
      {native ? profile && <p>{number(profile.contextLength)} requested context tokens.</p> :
        <p>Docker resources and benchmark time limits apply. Codex internal turn and output-token limits are unsupported.</p>}
      {!catalog.benchmarkAvailable && <ErrorBox error="Approve the ORION repository to run the benchmark suite."/>}
      <ErrorBox error={error}/>
      <div className="developer-benchmarks">{catalog.tasks.map(task => <article key={task.id}>
        <div><h3>{task.id} · {task.name}</h3><p>{task.description}</p></div>
        <div className="developer-task-actions"><span>{task.difficulty} · {duration(task.timeoutSeconds * 1000)}</span>
          <button className="button secondary" disabled={disabled} onClick={() => void start(task.id)}>Run {task.id}</button></div>
        <details><summary>Acceptance criteria</summary><ul>{task.acceptance.map(value => <li key={value}>{value}</li>)}</ul><p>{task.expected}</p></details>
      </article>)}</div>
    </div> : <form className="automation-form" onSubmit={submit}>
      <div className="form-grid">
        {harnessPicker}
        <label className="field">Approved repository<select value={repository} onChange={event => setSelectedRepo(event.target.value)}>
          {!catalog.repositories.length && <option value="">No repository approved</option>}
          {catalog.repositories.map(repo => <option key={repo.id} value={repo.id}>{repo.name}</option>)}
        </select></label>
        {models}
        <label className="field">Starting Git commit<input value={commit} onChange={event => setCommit(event.target.value)}
          placeholder="Full 40-character commit ID" required pattern="[a-fA-F0-9]{40}" maxLength={40}/></label>
        <label className="field">Timeout in seconds<input type="number" value={timeout} min={30} max={3600}
          onChange={event => setTimeoutSeconds(Number(event.target.value))} required/></label>
      </div>
      {status}
      <label className="field">Development instructions<textarea required maxLength={20000} rows={6} value={instructions}
        onChange={event => setInstructions(event.target.value)}/></label>
      <label><input type="checkbox" checked={readOnly} onChange={event => setReadOnly(event.target.checked)}/> Read-only investigation</label>
      <ErrorBox error={error}/>
      <div><button className="button primary" disabled={disabled}>Start execution</button></div>
    </form>}
  </Panel>
}

function BenchmarkFilters({ apply }: { apply: (filters: Filters) => void }) {
  return <Panel title="Benchmark filters">
    <form className="automation-form" onSubmit={event => {
      event.preventDefault()
      const data = new FormData(event.currentTarget)
      apply(Object.fromEntries([...data].map(([key, value]) => [key, String(value).trim()])))
    }} onReset={() => apply({})}>
      <div className="form-grid">
        <label className="field">Harness<select name="harness"><option value="">All harnesses</option>
          {Object.entries(harnessNames).map(([id, name]) => <option key={id} value={id}>{name}</option>)}</select></label>
        <label className="field">Model identifier<input name="model" maxLength={128}/></label>
        <label className="field">Harness version<input name="agent" maxLength={128} placeholder="Codex CLI 0.172.0"/></label>
        <label className="field">Benchmark version<input name="definitionVersion" maxLength={32}/></label>
        <label className="field">Profile<select name="profile"><option value="">All profiles</option>
          {['standard', 'extended', 'codex-runtime', 'legacy'].map(id =>
            <option key={id} value={id}>{id === 'legacy' ? 'Legacy profile' : profileName(id)}</option>)}</select></label>
      </div>
      <div className="developer-actions"><button className="button secondary">Apply filters</button><button type="reset" className="button secondary">Clear</button></div>
    </form>
  </Panel>
}

function History({ version, benchmark, path, query }: { version: number; benchmark: boolean; path: string; query: string }) {
  const [page, setPage] = useState(1)
  const data = useData<Page<Run>>(`/developer/runs?benchmark=${benchmark}&page=${page}&${query}`, version)
  return <Panel title={benchmark ? 'Benchmark history' : 'Development history'}>
    <ErrorBox error={data?.error}/>
    {data?.data?.items.length ? <div className="table-scroll"><table>
      <thead><tr><th>Task</th><th>Model</th><th>Status</th><th>Queued</th><th>Duration</th><th>Tokens</th><th>Files</th><th>Checks</th></tr></thead>
      <tbody>{data.data.items.map(run => <tr key={run.id}>
        <td><a className="table-title" href={`#${path}/${run.id}`}>{run.name}</a></td>
        <td>{run.spec.model.name}<br/><small>{harnessName(run.spec.harness)} · {benchmark && `${profileName(run.spec.profile)} · `}{run.summary?.agent ?? run.spec.agent}</small></td>
        <td><Badge value={spaced(run.outcome ?? run.status)}/></td><td>{date(run.queuedAt)}</td>
        <td>{duration(run.executionDurationMs)}</td><td>{number(run.summary?.totalTokens)}</td><td>{number(run.summary?.files)}</td>
        <td>{run.summary?.verificationSkippedReason ? <small>Skipped. {run.summary.verificationSkippedReason}</small> :
          run.summary?.checksTotal ? `${run.summary.checksPassed}/${run.summary.checksTotal}` : 'Unavailable'}</td>
      </tr>)}</tbody></table></div> : <Empty>{data?.data ? 'No attempts yet.' : data?.error ? 'History unavailable.' : 'Loading history…'}</Empty>}
    {data?.data && <Pagination page={page} size={data.data.size} total={data.data.total} setPage={setPage}/>}
  </Panel>
}

function Inspection({ id, version, path, notify }: { id: string; version: number; path: string; notify: (msg: string) => void }) {
  const state = useData<RunDetail>(`/developer/runs/${id}`, version)
  const [error, setError] = useState('')
  const [working, setWorking] = useState(false)
  const [now, setNow] = useState(Date.now)
  const running = state?.data?.run.status === 'Running'
  useEffect(() => {
    if (!running) return
    const timer = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(timer)
  }, [running])
  if (!state?.data) return <Panel title="Execution details" action={<a className="text-link" href={`#${path}`}>Back to tasks</a>}>
    <ErrorBox error={state?.error}/>{!state?.error && <Empty>Loading execution…</Empty>}
  </Panel>
  const { run, instructions, result, logs } = state.data
  const coding = result?.coding
  const codex = run.spec.codex
  const liveElapsed = running && run.startedAt
    ? Math.max(result?.codex?.elapsedMs ?? 0, (run.executionDurationMs ?? 0) + now - Date.parse(run.startedAt))
    : run.executionDurationMs
  const workspace = result?.codex?.workspace
  const files = result?.changes?.files.length ?? workspace?.changedFiles

  async function cancel(batch?: string) {
    setError('')
    setWorking(true)
    try {
      await api(batch ? `/developer/batches/${batch}/cancel` : `/developer/runs/${id}/cancel`, 'POST')
      notify(batch ? 'Suite cancellation requested.' : 'Cancellation requested.')
    } catch (err) { setError((err as Error).message) }
    finally { setWorking(false) }
  }

  function downloadPatch(diff: string) {
    const url = URL.createObjectURL(new Blob([diff], { type: 'text/plain' }))
    const link = document.createElement('a')
    link.href = url
    link.download = `orion-${id}.patch`
    link.click()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  }

  return <Panel title={run.name} subtitle={run.phase ?? run.status} action={<a className="text-link" href={`#${path}`}>Back to tasks</a>}>
    <div className="automation-form developer-detail">
      <div className="developer-actions">
        <Badge value={spaced(run.outcome ?? run.status)}/>
        {isActive(run) && <button className="button secondary" disabled={working || run.cancelRequested} onClick={() => void cancel()}>
          {run.cancelRequested ? 'Cancellation requested' : 'Cancel execution'}</button>}
        {run.spec.batchId && <button className="button secondary" disabled={working} onClick={() => void cancel(run.spec.batchId!)}>Cancel remaining suite</button>}
      </div>
      <ErrorBox error={error || state.error || run.error || undefined}/>
      {result?.reviewReason && <p>{result.reviewReason}</p>}
      {result?.review && <p>Owner review · {date(result.review.timestamp)} · {spaced(result.review.outcome)}. {result.review.notes}</p>}
      {run.outcome === 'ManualReviewRequired' && <ReviewForm id={id} notify={notify}/>}
      <dl className="developer-metadata">
        <div><dt>Repository and commit</dt><dd>{run.spec.repository} · <code>{run.spec.commit}</code></dd></div>
        <div><dt>Model</dt><dd>{result?.codex?.reportedModel ?? run.spec.model.name}
          {run.spec.model.quantization && ` · ${run.spec.model.quantization}`}</dd></div>
        <div><dt>Coding harness</dt><dd>{harnessName(run.spec.harness)} · {result?.agent ?? run.spec.agent}</dd></div>
        <div><dt>Inference provider</dt><dd>{run.spec.inferenceProvider} {result?.ollamaVersion ?? ''}
          {codex && ` · ${authName(codex.authentication)}`}</dd></div>
        {run.spec.benchmark && <div><dt>Resource profile</dt><dd>{profileName(run.spec.profile)}{run.spec.inference
          ? ` · ${run.spec.limits.turns} turns · ${number(run.spec.inference.outputTokens)} output tokens per turn`
          : ' · Internal turn and output limits unsupported'}</dd></div>}
        <div><dt>Sandbox limits</dt><dd>{run.spec.limits.cpus} CPUs · {run.spec.limits.memoryMiB} MiB RAM · {run.spec.limits.workspaceMiB} MiB workspace · {run.spec.limits.pids} PIDs</dd></div>
        {result?.codingTermination && <div><dt>Coding termination</dt><dd>{spaced(result.codingTermination)}</dd></div>}
        <div><dt>Context</dt><dd>{run.spec.inference ? `${number(run.spec.inference.contextLength)} requested` :
          codex?.contextWindow ? `${number(codex.contextWindow)} configured` : 'Codex model default'}
          {result?.codex?.reportedContextWindow != null && ` · ${number(result.codex.reportedContextWindow)} reported by Codex`}
          {result?.actualContextLength != null && ` · ${number(result.actualContextLength)} loaded in Ollama`}</dd></div>
        {result?.codex && <>
          <div><dt>Workspace tools</dt><dd>{result.codex.toolCalls} calls · {result.codex.toolFailures} failures
            {result.codex.truncatedToolResponses != null && ` · ${result.codex.truncatedToolResponses} truncated responses`}</dd></div>
          {(workspace || result.changes) && <div><dt>Changed files</dt><dd>{number(files)}
            {workspace?.afterToolCall ? ` · last live sample after call #${workspace.afterToolCall}` :
              !result.changes && ' · starting snapshot'}
            {!!workspace?.unchangedSamples && ` · unchanged across ${workspace.unchangedSamples} consecutive comparisons`}
          </dd></div>}
          <div><dt>Cached input and reasoning tokens</dt><dd>{number(result.codex.cachedInputTokens)} / {number(result.codex.reasoningOutputTokens)}</dd></div>
          {(result.codex.reasoningEffort || result.codex.serviceTier) && <div><dt>Codex inference settings</dt>
            <dd>{[result.codex.reasoningEffort, result.codex.serviceTier].filter(Boolean).join(' · ')}</dd></div>}
        </>}
        {coding && <>
          <div><dt>Coding turn</dt><dd>{coding.turn} / {run.spec.limits.turns} · {coding.remainingTurns} remaining · {coding.reservedTurns} reserved for verification and repair</dd></div>
          <div><dt>Prompt context utilisation</dt><dd>{coding.contextUtilization == null ? 'Unavailable' : `${number(coding.contextUtilization * 100)}%`}
            {' · '}{number(coding.reportedPromptTokens)} reported{coding.measuredTurn != null && ` on turn ${coding.measuredTurn}`}
            {' · '}{number(coding.estimatedPromptTokens)} latest estimate</dd></div>
          <div><dt>Context compactions</dt><dd>{coding.compactions} · {coding.omittedRounds} rounds omitted</dd></div>
          <div><dt>Coding diagnostics</dt><dd>{coding.generationLimitHits} generation limit hits · {coding.toolFailures} tool failures
            {!!coding.rejectedToolBatches && ` (${coding.rejectedToolBatches} rejected batches)`} · {coding.repairAttempts} repair attempts</dd></div>
        </>}
        <div><dt>Queued / started / finished</dt><dd>{date(run.queuedAt)} / {date(run.startedAt)} / {date(run.finishedAt)}</dd></div>
        <div><dt>Execution / time limit</dt><dd>{duration(liveElapsed)} / {duration(run.timeoutSeconds * 1000)}</dd></div>
        <div><dt>Input / output / total tokens</dt><dd>{number(result?.inputTokens)} / {number(result?.outputTokens)} / {number(result?.totalTokens)}</dd></div>
        <div><dt>Generation speed</dt><dd>{result?.tokensPerSecond == null ? 'Unavailable' : `${number(result.tokensPerSecond)} tokens/s`}</dd></div>
        <div><dt>Sampled host GPU VRAM peak</dt><dd>{memory(result?.peakVramMiB, 1024)} {result?.gpu && `· ${result.gpu}`}</dd></div>
        <div><dt>Agent sandbox memory peak</dt><dd>{memory(result?.peakSandboxMemoryBytes, 1024 ** 3)}</dd></div>
      </dl>
      <details><summary>Instructions</summary><pre>{instructions}</pre></details>
      <details><summary>Reproducibility metadata</summary><pre>{JSON.stringify({ ...run.spec, agent: result?.agent ?? run.spec.agent, hardware: {
        gpu: result?.gpu, gpuTotalMiB: result?.gpuTotalMiB, hostMemoryBytes: result?.hostMemoryBytes,
        logicalProcessors: result?.logicalProcessors, architecture: result?.processorArchitecture }, timeoutSeconds: run.timeoutSeconds }, null, 2)}</pre></details>
      {!!result?.codex?.activity?.length && <details open>
        <summary>Codex activity</summary>
        {!!result.codex.omittedActivity && <p>{result.codex.omittedActivity} older entries omitted.</p>}
        <ol className="codex-activity">
          {result.codex.activity.map(entry => <li key={entry.sequence}>
            <CodexActivityEntry entry={entry} running={running}/>
          </li>)}
        </ol>
      </details>}
      {result?.output && <details open><summary>Agent output</summary><pre>{result.output}</pre></details>}
      {result?.changes && <details open><summary>Changed files and Git diff</summary>
        <ul>{result.changes.files.map(file => <li key={file}><code>{file}</code></li>)}</ul>
        {result.changes.prohibited.length > 0 && <ErrorBox error={`Prohibited paths: ${result.changes.prohibited.join(', ')}`}/>}
        {result.changes.diffTruncated && <p>The diff exceeded the capture limit and is truncated.</p>}
        {result.changes.diff && <><button className="button secondary" onClick={() => downloadPatch(result.changes!.diff)}>Download diff</button><pre>{result.changes.diff}</pre></>}
      </details>}
      {result?.codingVerification?.length ? <details open><summary>Candidate verification and repair</summary>
        {result.codingVerification.map(attempt => <details key={attempt.attempt} className="developer-check">
          <summary>Attempt {attempt.attempt} · {attempt.status}</summary>
          {attempt.checks.map(check => <details key={check.name} className="developer-check">
            <summary>{check.name} · {check.passed ? 'Passed' : 'Failed'}</summary><pre>{check.output}</pre>
          </details>)}
        </details>)}
      </details> : null}
      {result?.verificationSkippedReason && <p>Independent verification skipped. {result.verificationSkippedReason}</p>}
      {result?.checks?.length ? <details open><summary>Build, test and acceptance results</summary>
        {result.checks.map(check => <details key={check.name} className="developer-check"><summary>{spaced(check.name)} · {check.passed ? 'Passed' : 'Failed'}</summary><pre>{check.output}</pre></details>)}
      </details> : null}
      <details open><summary>Execution logs</summary><ul className="developer-logs">{logs.map((log, index) =>
        <li key={index}><time>{date(log.timestamp)}</time><pre>{log.message}</pre></li>)}</ul></details>
    </div>
  </Panel>
}

function CodexActivityEntry({ entry, running }: { entry: CodexActivity; running: boolean }) {
  const tool = entry.tool
  const elapsed = duration(entry.elapsedMs)
  if (!tool) {
    const label = entry.kind === 'plan' ? 'Plan update' : entry.kind === 'commentary' ? 'Agent commentary'
      : entry.kind === 'partialAnswer' ? 'Partial answer' : 'Agent message'
    return <div><p>{elapsed} · {label}</p><pre>{entry.text}</pre></div>
  }
  const firstLine = tool.command?.split('\n', 1)[0]
  const preview = firstLine && (firstLine.length > 110 ? firstLine.slice(0, 110) + '…' : firstLine)
  const status = tool.exitCode != null ? `exit ${tool.exitCode}`
    : tool.failure ? 'failed' : running ? 'running' : 'completion unavailable'
  return <details>
    <summary>
      {elapsed} · #{tool.call} {tool.name}
      {(preview || tool.path) && <> · <code>{preview || tool.path}</code></>}
      {tool.startLine != null && ` · lines ${tool.startLine}–${tool.endLine}`}
      {' · '}{status}
      {tool.recentIdenticalCalls >= 3 && ` · ${tool.recentIdenticalCalls} identical calls in the last 12 accepted calls`}
    </summary>
    {tool.command && <pre>{tool.command}</pre>}
    {tool.durationMs != null && <p>Tool duration {duration(tool.durationMs)}</p>}
    {tool.failure && <p>{tool.failure}</p>}
    {tool.stderr && <><p>Stderr</p><pre>{tool.stderr}</pre></>}
    {tool.stdout && <><p>Stdout</p><pre>{tool.stdout}</pre></>}
    {tool.responseTruncated && <p>The tool response sent to Codex was truncated.</p>}
    {tool.previewTruncated && <p>The dashboard preview was truncated.</p>}
  </details>
}

function ReviewForm({ id, notify }: { id: string; notify: (msg: string) => void }) {
  const [outcome, setOutcome] = useState('Passed')
  const [notes, setNotes] = useState('')
  const [error, setError] = useState('')
  const [working, setWorking] = useState(false)
  async function submit(event: FormEvent) {
    event.preventDefault()
    setWorking(true)
    setError('')
    try {
      await api(`/developer/runs/${id}/review`, 'POST', { outcome, notes })
      notify('Manual review recorded.')
    } catch (err) { setError((err as Error).message) }
    finally { setWorking(false) }
  }

  return <details>
    <summary>Record manual review</summary>
    <form className="developer-review" onSubmit={submit}>
      <label className="field">Outcome<select value={outcome} onChange={event => setOutcome(event.target.value)}>
        {['Passed', 'PartiallyPassed', 'Failed'].map(value => <option key={value} value={value}>{spaced(value)}</option>)}
      </select></label>
      <label className="field">Review notes<textarea value={notes} rows={2} maxLength={2000} required onChange={event => setNotes(event.target.value)}/></label>
      <ErrorBox error={error}/>
      <div><button className="button secondary" disabled={working || !notes.trim()}>Save review</button></div>
    </form>
  </details>
}

function Compare({ version, query }: { version: number; query: string }) {
  const state = useData<Comparison[]>(`/developer/compare?${query}`, version)
  return <Panel title="Model comparisons" subtitle="Each group shares a harness version, benchmark definition, commit, resource profile, and runtime.">
    <ErrorBox error={state?.error}/>
    {state?.data?.length ? <div className="automation-form developer-detail">
      {state.data.map(group => <details key={group.key} open>
        <summary>{group.id} · {group.name} · definition {group.definitionVersion} · {group.commit.slice(0, 12)} · {group.key.slice(0, 8)}</summary>
        <p>{harnessName(group.harness)} · {group.agent} · {group.inferenceProvider} · {profileName(group.profile)}
          {group.turns == null ? ' · Internal turn and output limits unsupported' :
            ` · ${group.turns} turns · ${number(group.outputTokens)} output tokens per turn`}
          {group.contextLength != null && ` · ${number(group.contextLength)} configured context`}
          {group.actualContextLength != null && ` · ${number(group.actualContextLength)} loaded`} · {duration(group.timeoutSeconds * 1000)} limit
          {group.gpu ? ` · ${group.gpu}` : ''}{group.ollamaVersion ? ` · Ollama ${group.ollamaVersion}` : ''}</p>
        <div className="table-scroll"><table>
          <thead><tr><th>Model</th><th>Attempts</th><th>Pass / partial / fail</th><th>Review / other</th><th>Completion</th>
            <th>Avg duration</th><th>Avg tokens</th><th>Avg files</th><th>Checks</th><th>Peak VRAM</th><th>Peak sandbox RAM</th></tr></thead>
          <tbody>{group.models.map(item => <tr key={`${item.model.name}/${item.model.digest}`}>
            <td>{item.model.name}{item.model.digest && <><br/><small>{item.model.quantization ?? 'Quantisation unavailable'} · {item.model.digest.slice(0, 12)}</small></>}</td>
            <td>{item.attempts}</td><td>{item.passed} / {item.partial} / {item.failed}</td><td>{item.review} / {item.other}</td>
            <td>{Math.round(item.completionRate * 100)}%</td><td>{duration(item.averageDurationMs == null ? null : Math.round(item.averageDurationMs))}</td>
            <td>{number(item.averageTokens)}</td><td>{number(item.averageFiles)}</td><td>{item.checksPassed}/{item.checksTotal}</td>
            <td>{memory(item.peakVramMiB, 1024)}</td><td>{memory(item.peakSandboxMemoryBytes, 1024 ** 3)}</td>
          </tr>)}</tbody>
        </table></div>
      </details>)}
    </div> : <Empty>{state?.data ? 'Completed benchmark attempts will appear here.' : state?.error ? 'Comparisons unavailable.' : 'Loading comparisons…'}</Empty>}
  </Panel>
}
