import { useEffect, useState, type FormEvent } from 'react'
import { ArrowUpRight, CalendarClock, ChevronDown, Code2, Edit3, Play, Plus, RadioTower, Search, X } from 'lucide-react'
import { Badge, Empty, ErrorBox, navigate, Pagination, Panel } from './App'
import { api, date, duration, statuses, triggers, useData, type Automation, type AutomationInput,
  type AutomationRow, type Details, type EventRow, type Page, type Receipt, type Run, type Trigger } from './api'

type PageProps = { version: number; selected?: string; notify: (message: string) => void }
const safeError = (e: unknown) => e instanceof Error ? e.message : 'The request failed.'

export function ActivityPage({ version, selected, notify }: PageProps) {
  const [page, setPage] = useState(1)
  const [search, setSearch] = useState('')
  const [status, setStatus] = useState('')
  const [trigger, setTrigger] = useState('')
  const query = new URLSearchParams({ page: String(page), size: '15' })
  if (search.trim()) query.set('search', search.trim())
  if (status) query.set('status', status)
  if (trigger) query.set('trigger', trigger)
  const result = useData<Page<Run>>(`/executions?${query}`, version)
  const details = useData<Details>(selected ? `/executions/${selected}` : null, version)
  const [error, setError] = useState('')
  async function cancel(id: string) {
    setError('')
    try { await api(`/executions/${id}/cancel`, 'POST'); notify('Cancellation requested.') }
    catch (e) { setError(safeError(e)) }
  }
  return <div className="page-content">
    {selected && <Panel title={details?.data?.run.automationName ?? 'Execution details'}
      subtitle={details?.data ? `${details.data.run.trigger} · ${date(details.data.run.queuedAt)}` : undefined}
      action={<button className="icon-button" aria-label="Close execution details" onClick={() => navigate('activity')}><X size={19}/></button>}>
      <ErrorBox error={details?.error || error}/>
      {details?.data ? <div className="detail"><RunDetails details={details.data} cancel={cancel}/></div>
        : !details?.error && <Empty>Loading execution…</Empty>}
    </Panel>}
    <Panel title="Execution history">
      <div className="filters"><label className="search-field"><Search size={17}/><input aria-label="Search executions"
        placeholder="Search names, results or errors" value={search} maxLength={120} onChange={e => { setSearch(e.target.value); setPage(1) }}/></label>
        <select aria-label="Execution status" value={status} onChange={e => { setStatus(e.target.value); setPage(1) }}>
          <option value="">All statuses</option>{statuses.map(s => <option key={s}>{s}</option>)}</select>
        <select aria-label="Trigger source" value={trigger} onChange={e => { setTrigger(e.target.value); setPage(1) }}>
          <option value="">All triggers</option>{triggers.map(t => <option key={t}>{t}</option>)}</select></div>
      <ErrorBox error={result?.error}/>
      {result?.data?.items.length ? <div className="table-scroll"><table><thead><tr>
        <th>Automation</th><th>Status</th><th>Trigger</th><th>Queued</th><th>Duration</th><th><span className="sr-only">Details</span></th>
      </tr></thead><tbody>{result.data.items.map(run => <tr key={run.id}>
        <td><a href={`#activity/${run.id}`} className="table-title">{run.automationName}</a></td>
        <td><Badge value={run.status}/></td><td>{run.eventSource ?? run.trigger}</td><td>{date(run.queuedAt)}</td>
        <td>{duration(run.executionDurationMs)}</td><td><a className="icon-button" aria-label={`View ${run.automationName} execution`}
          href={selected === run.id ? '#activity' : `#activity/${run.id}`}><ChevronDown size={17} className={selected === run.id ? 'rotate-180' : ''}/></a></td>
      </tr>)}</tbody></table></div> : !result?.error && <Empty>{result?.data ? 'No executions match these filters.' : 'Loading history…'}</Empty>}
      {result?.data && <Pagination {...result.data} setPage={setPage}/>}
    </Panel>
  </div>
}

function RunDetails({ details, cancel }: { details: Details; cancel: (id: string) => Promise<void> }) {
  const { run } = details
  const active = run.status === 'Queued' || run.status === 'Running'
  const [busy, setBusy] = useState(false)
  async function request() { setBusy(true); try { await cancel(run.id) } finally { setBusy(false) } }
  return <>
    <div className="flex flex-wrap items-center justify-between gap-4"><Badge value={run.status}/>
      {active && <button className="button secondary" onClick={() => void request()} disabled={busy || details.cancelRequested}>
        {details.cancelRequested ? 'Cancellation requested' : 'Cancel execution'}</button>}</div>
    <dl className="definition">
      <div><dt>Model</dt><dd>{details.model ?? '—'}</dd></div>
      <div><dt>Queue duration</dt><dd>{duration(run.queueDurationMs)}</dd></div>
      <div><dt>Execution duration</dt><dd>{duration(run.executionDurationMs)}</dd></div>
      <div><dt>Attempts</dt><dd>{details.attempt}</dd></div>
      <div><dt>Started</dt><dd>{date(run.startedAt)}</dd></div><div><dt>Finished</dt><dd>{date(run.finishedAt)}</dd></div>
      {run.scheduledFor && <div><dt>Scheduled for</dt><dd>{date(run.scheduledFor)}</dd></div>}
      {details.incomingEventId && <div><dt>Incoming event</dt><dd><a className="text-link" href={`#events/${details.incomingEventId}`}>View event <ArrowUpRight size={14}/></a></dd></div>}
    </dl>
    <ErrorBox error={details.error ?? undefined}/>
    {details.response && <section><h3>Agent response</h3><div className="response">{details.response}</div></section>}
    {details.usage != null && <details className="disclosure"><summary>Token usage</summary><pre>{JSON.stringify(details.usage, null, 2)}</pre></details>}
    <section><h3>Execution logs</h3>{details.logs.length ? <ol className="logs">{details.logs.map((log, i) =>
      <li key={i}><time>{date(log.timestamp)}</time><span className={log.level === 'warn' ? 'warn-text' : ''}>{log.message}</span></li>)}</ol> : <p>No log entries.</p>}</section>
  </>
}

const initialAutomation: AutomationInput = { name: '', description: '', instructions: '', trigger: 'Manual', cron: null,
  eventSource: null, eventType: null, enabled: true, timeoutSeconds: 180, maxRetries: 1 }

export function AutomationsPage({ version, selected, notify }: PageProps) {
  const result = useData<AutomationRow[]>('/automations', version)
  const [creating, setCreating] = useState(false)
  const [error, setError] = useState('')
  const [pending, setPending] = useState('')
  const active = result?.data?.find(row => row.automation.id === selected)?.automation
  useEffect(() => { if (selected) setCreating(false) }, [selected])
  async function command(automation: Automation, run: boolean) {
    setError(''); setPending(automation.id)
    try {
      if (run) {
        const receipt = await api<{ id: string }>(`/automations/${automation.id}/run`, 'POST')
        notify('Execution queued.'); navigate('activity', receipt.id)
      } else {
        await api(`/automations/${automation.id}`, 'PUT', { ...automation, enabled: !automation.enabled })
        notify(automation.enabled ? 'Automation disabled.' : 'Automation enabled.')
      }
    } catch (e) { setError(safeError(e)) }
    finally { setPending('') }
  }
  return <div className="page-content">
    <div className="flex justify-end"><button className="button primary" onClick={() => { navigate('automations'); setCreating(true) }}>
      <Plus size={17}/> New automation</button></div>
    {(creating || active) && <AutomationForm key={active?.id ?? 'new'} automation={active}
      close={() => { setCreating(false); navigate('automations') }} saved={() => {
        notify(active ? 'Automation updated.' : 'Automation created.'); setCreating(false); navigate('automations')
      }}/>}
    <ErrorBox error={result?.error || error}/>
    {result?.data?.length ? <div className="automation-grid">{result.data.map(({ automation: a, lastStatus }) =>
      <article className="panel automation-card" key={a.id}>
        <div className="automation-head"><span className="row-icon blue">{a.trigger === 'Scheduled' ? <CalendarClock size={20}/> :
          a.trigger === 'Event' ? <RadioTower size={20}/> : <Play size={19}/>}</span><Badge value={a.enabled ? 'Enabled' : 'Disabled'}/></div>
        <h2>{a.name}</h2><p>{a.description || 'No description.'}</p>
        <dl className="automation-facts"><div><dt>Trigger</dt><dd>{a.trigger}{a.cron ? ` · ${a.cron}` : a.eventSource ? ` · ${a.eventSource}/${a.eventType}` : ''}</dd></div>
          <div><dt>Next run</dt><dd>{date(a.nextRunAt)}</dd></div><div><dt>Last run</dt><dd>{lastStatus ? <Badge value={lastStatus}/> : '—'}</dd></div></dl>
        <div className="card-actions"><button className="button secondary" disabled={!a.enabled || pending === a.id}
          onClick={() => void command(a, true)}><Play size={15}/> Run now</button>
          <button className="button subtle" disabled={pending === a.id} onClick={() => void command(a, false)}>{a.enabled ? 'Disable' : 'Enable'}</button>
          <a className="icon-button" aria-label={`Edit ${a.name}`} href={`#automations/${a.id}`}><Edit3 size={16}/></a></div>
      </article>)}</div> : !result?.error && <Empty>{result?.data ? 'Create an automation to get started.' : 'Loading automations…'}</Empty>}
  </div>
}

function AutomationForm({ automation, close, saved }: { automation?: Automation; close: () => void; saved: () => void }) {
  const [form, setForm] = useState<AutomationInput>(automation ?? initialAutomation)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const set = <K extends keyof AutomationInput>(key: K, value: AutomationInput[K]) => setForm(current => ({ ...current, [key]: value }))
  async function submit(event: FormEvent) {
    event.preventDefault(); setBusy(true); setError('')
    try {
      await api(automation ? `/automations/${automation.id}` : '/automations', automation ? 'PUT' : 'POST', form); saved()
    } catch (e) { setError(safeError(e)) }
    finally { setBusy(false) }
  }
  return <Panel title={automation ? 'Edit automation' : 'Create automation'} action={<button className="icon-button" onClick={close} aria-label="Close editor"><X size={19}/></button>}>
    <form className="automation-form" onSubmit={submit}>
      <div className="form-grid"><label className="field">Name<input autoFocus value={form.name} maxLength={100} onChange={e => set('name', e.target.value)} required/></label>
        <label className="field">Description<input value={form.description} maxLength={1000} onChange={e => set('description', e.target.value)}/></label></div>
      <label className="field">Agent instructions<textarea rows={5} value={form.instructions} maxLength={12000} onChange={e => set('instructions', e.target.value)} required/></label>
      <div className="form-grid"><div className="field"><label htmlFor="automation-trigger">Trigger</label>
        <select id="automation-trigger" value={form.trigger} onChange={e => set('trigger', e.target.value as Trigger)}>
          {triggers.map(t => <option key={t}>{t}</option>)}</select></div>
        {form.trigger === 'Scheduled' && <label className="field">Cron expression<input value={form.cron ?? ''} maxLength={120}
          placeholder="0 9 1 * *" onChange={e => set('cron', e.target.value)} required/><small>Five fields · Australia/Sydney</small></label>}
        {form.trigger === 'Event' && <><label className="field">Event source<input value={form.eventSource ?? ''} onChange={e => set('eventSource', e.target.value)} maxLength={80} required/></label>
          <label className="field">Event type<input value={form.eventType ?? ''} onChange={e => set('eventType', e.target.value)} maxLength={80} required/></label></>}
        <label className="field">Timeout in seconds<input type="number" min={5} max={3600} value={Number.isNaN(form.timeoutSeconds) ? '' : form.timeoutSeconds} onChange={e => set('timeoutSeconds', e.target.valueAsNumber)} required/></label>
        <label className="field">Maximum retries<input type="number" min={0} max={3} value={Number.isNaN(form.maxRetries) ? '' : form.maxRetries} onChange={e => set('maxRetries', e.target.valueAsNumber)} required/><small>Applies to transient admission failures.</small></label></div>
      <label className="checkbox"><input type="checkbox" checked={form.enabled} onChange={e => set('enabled', e.target.checked)}/> Enabled</label>
      <ErrorBox error={error}/>
      <div className="flex gap-3"><button className="button primary" disabled={busy}>{busy ? 'Saving…' : 'Save automation'}</button>
        <button className="button secondary" type="button" onClick={close}>Cancel</button></div>
    </form>
  </Panel>
}

export function EventsPage({ version, selected, notify }: PageProps) {
  const [page, setPage] = useState(1)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState('')
  const result = useData<Page<EventRow>>(`/events?page=${page}`, version)
  const event = useData<EventRow>(selected ? `/events/${selected}` : null, version)
  async function testEvent() {
    setPending(true); setError('')
    try {
      const receipt = await api<Receipt>('/events/test', 'POST')
      setPage(1); navigate('events', receipt.id)
      notify(`Test event received. ${receipt.executionIds.length} execution(s) queued.`)
    } catch (e) { setError(safeError(e)) }
    finally { setPending(false) }
  }
  return <div className="page-content">
    <div className="flex justify-end"><button className="button primary" disabled={pending} onClick={() => void testEvent()}><RadioTower size={17}/> Send test event</button></div>
    {selected && <Panel title="Event details" subtitle={event?.data?.externalId}
      action={<button className="icon-button" aria-label="Close event details" onClick={() => navigate('events')}><X size={19}/></button>}>
      <ErrorBox error={event?.error}/>
      {event?.data ? <div className="detail"><dl className="definition"><div><dt>Source</dt><dd>{event.data.source}</dd></div>
        <div><dt>Type</dt><dd>{event.data.type}</dd></div><div><dt>Event time</dt><dd>{date(event.data.timestamp)}</dd></div>
        <div><dt>Processed</dt><dd>{date(event.data.processedAt)}</dd></div></dl>
        <section><h3>JSON payload</h3><pre>{JSON.stringify(event.data.payload, null, 2)}</pre></section>
        <section><h3>Associated executions</h3>{event.data.executions.length ? <ul className="linked-runs">
          {event.data.executions.map(run => <li key={run.id}><a className="text-link" href={`#activity/${run.id}`}>{run.automationName} <ArrowUpRight size={14}/></a><Badge value={run.status}/></li>)}</ul>
          : <p>No matching automations.</p>}</section></div> : !event?.error && <Empty>Loading event…</Empty>}
    </Panel>}
    <Panel title="Received events"><ErrorBox error={result?.error || error}/>
      {result?.data?.items.length ? <div className="table-scroll"><table><thead><tr>
        <th>Source</th><th>Type</th><th>Received</th><th>Processing</th><th>Executions</th><th><span className="sr-only">Payload</span></th>
      </tr></thead><tbody>{result.data.items.map(e => <tr key={e.id}>
        <td><a className="table-title" href={`#events/${e.id}`}>{e.source}</a></td><td>{e.type}</td><td>{date(e.receivedAt)}</td>
        <td><Badge value={e.executions.length ? 'Matched' : 'No match'}/></td><td>{e.executions.length}</td>
        <td><a className="icon-button" href={`#events/${e.id}`} aria-label={`Inspect ${e.source} event payload`}><Code2 size={17}/></a></td>
      </tr>)}</tbody></table></div> : !result?.error && <Empty>{result?.data ? 'No incoming events recorded.' : 'Loading events…'}</Empty>}
      {result?.data && <Pagination {...result.data} setPage={setPage}/>}
    </Panel>
  </div>
}
