import { Activity, ArrowRight, CalendarClock, CheckCircle2, CircleX, Crosshair, Cpu, Gauge, Layers3, Radio, Server, Timer } from 'lucide-react'
import { lazy, Suspense } from 'react'
import { Badge, Empty, ErrorBox, Panel } from './App'
import { date, duration, gib, useData, type Overview, type System } from './api'

const ExecutionChart = lazy(() => import('./ExecutionChart'))

export function OverviewPage({ version }: { version: number }) {
  const overview = useData<Overview>('/overview', version)
  const system = useData<System>('/system', 0, 12_000)
  const data = overview?.data
  const cards = [
    { name: 'Completed', value: data?.completed, info: 'Successful executions', icon: CheckCircle2, tone: 'mint' },
    { name: 'Success rate', value: data?.successRate == null ? null : `${(data.successRate * 100).toFixed(0)}%`, info: 'Of completed, failed and interrupted runs', icon: Crosshair, tone: 'blue' },
    { name: 'Failed', value: data?.failed, info: 'Executions with an error', icon: CircleX, tone: 'rose' },
    { name: 'Running / queued', value: data ? `${data.running} / ${data.queued}` : null, info: 'Current workload', icon: Layers3, tone: 'amber' },
  ]
  return <div className="page-content">
    <ErrorBox error={overview?.error}/>
    <div className="metrics">{cards.map(card => <article className="panel metric" key={card.name}>
      <div className="metric-top"><span>{card.name}</span><span className={`metric-icon ${card.tone}`}><card.icon size={18}/></span></div>
      <strong>{overview?.error ? '—' : card.value ?? '—'}</strong><small>{card.info}</small>
    </article>)}</div>
    <div className="overview-grid">
      <Panel title="Execution activity" subtitle="Runs queued per day in Australia/Sydney">
        <div className="chart">
          {data && !overview?.error ? <Suspense fallback={<Empty>Loading chart…</Empty>}><ExecutionChart data={data.chart}/></Suspense> : <Empty>{overview?.error ? 'Activity unavailable' : 'Loading execution activity…'}</Empty>}
        </div>
        <div className="chart-key"><span><i/> All runs</span><span><i/> Failed or interrupted</span></div>
      </Panel>
      <Panel title="Connectivity" subtitle="Local services" action={<a href="#system" className="text-link" aria-label="View system"><ArrowRight size={17}/></a>}>
        <ServiceRows data={system?.error ? undefined : system?.data} loading={!system?.data && !system?.error}/>
        <ErrorBox error={system?.error}/>
      </Panel>
    </div>
    <div className="overview-grid">
      <Panel title="Recent accomplishments" subtitle="Latest completed work" action={<a href="#activity" className="text-link">View activity <ArrowRight size={15}/></a>}>
        {data?.recent.length ? <div className="feed">{data.recent.map(run => <a key={run.id} href={`#activity/${run.id}`}>
          <span className="row-icon mint"><CheckCircle2 size={17}/></span><div><strong>{run.automationName}</strong><p>{run.summary || 'Completed'}</p></div>
          <time>{date(run.finishedAt)}</time></a>)}</div> : <Empty>{overview?.error ? 'Results unavailable' : data ? 'Completed reports will appear here.' : 'Loading results…'}</Empty>}
      </Panel>
      <Panel title="Upcoming schedules" subtitle="Next scheduled runs">
        {data?.upcoming.length ? <div className="feed">{data.upcoming.map(item => <a key={item.id} href={`#automations/${item.id}`}>
          <span className="row-icon blue"><CalendarClock size={17}/></span><div><strong>{item.name}</strong><p>{date(item.nextRunAt)}</p></div></a>)}</div>
          : <Empty>{overview?.error ? 'Schedules unavailable' : data ? 'No enabled schedules.' : 'Loading schedules…'}</Empty>}
      </Panel>
    </div>
  </div>
}

function ServiceRows({ data, loading }: { data?: System; loading: boolean }) {
  const rows = [
    { title: 'ORION backend', desc: 'Application API', icon: Server, value: data?.backend },
    { title: 'Hermes Agent', desc: data?.hermes.detail ?? 'Agent gateway', icon: Radio, value: data?.hermes.connected,
      restricted: data?.hermes.connected && !data.hermes.restricted },
    { title: 'Ollama', desc: data?.ollama.version ? `Version ${data.ollama.version}` : 'Local inference server', icon: Cpu, value: data?.ollama.connected },
  ]
  return <div className="services">{rows.map(row => <div className="service-row" key={row.title}>
    <span className="row-icon"><row.icon size={17}/></span><div><strong>{row.title}</strong><p>{row.desc}</p></div>
    <Badge value={loading ? 'Checking' : row.restricted ? 'Restricted' : row.value ? 'Connected' : row.value === false || row.title === 'ORION backend' ? 'Disconnected' : 'Unavailable'}/>
  </div>)}</div>
}

export function SystemPage({ version }: { version: number }) {
  const state = useData<System>('/system', version, 8000)
  const data = state?.error ? undefined : state?.data
  return <div className="page-content">
    <ErrorBox error={state?.error}/>
    <div className="equal-grid">
      <Panel title="Services"><ServiceRows data={data} loading={!state}/></Panel>
      <Panel title="Worker and uptime"><div className="services">
        <div className="service-row"><span className="row-icon"><Activity size={17}/></span><div><strong>Background worker</strong><p>{data?.worker ?? 'Unavailable'}</p></div></div>
        <div className="service-row"><span className="row-icon"><Timer size={17}/></span><div><strong>Application uptime</strong><p>{data ? duration(data.uptimeSeconds * 1000) : 'Unavailable'}</p></div></div>
      </div></Panel>
      <Panel title="Loaded models" subtitle="Reported by Ollama">
        {data?.ollama.models.length ? <div className="services">{data.ollama.models.map(model => <div className="service-row" key={model.name}>
          <span className="row-icon blue"><Cpu size={17}/></span><div><strong>{model.name}</strong><p>{model.contextLength?.toLocaleString() ?? 'Unknown'} context tokens
            {model.vramBytes !== null && ` · ${gib(model.vramBytes)} VRAM`}</p></div></div>)}</div>
          : <Empty>{data?.ollama.connected ? 'Ollama has no model loaded.' : 'Model information unavailable.'}</Empty>}
      </Panel>
      <Panel title="Hardware" subtitle="Host telemetry">
        <div className="hardware"><Gauge size={18}/><strong>{data?.gpu?.name ?? 'GPU unavailable'}</strong>
          <Meter name="GPU compute" value={data?.gpu?.utilization}/>
          <Meter name="VRAM" value={data?.gpu?.vramUtilization}
            detail={data?.gpu ? `${vram(data.gpu.usedMiB)} used / ${vram(data.gpu.totalMiB)} total` : undefined}/>
          <Meter name="System memory" value={data?.memory?.utilization}
            detail={data?.memory ? `${gib(data.memory.usedBytes)} / ${gib(data.memory.totalBytes)}` : undefined}/></div>
      </Panel>
    </div>
  </div>
}

const vram = (mib: number | null) => mib == null ? 'Unavailable' : `${(mib / 1024).toFixed(2)} GiB`

function Meter({ name, value, detail }: { name: string; value?: number | null; detail?: string }) {
  const reading = value != null && Number.isFinite(value) && value >= 0 && value <= 100 ? value : null
  return <div className="meter"><div><strong>{name}</strong><span>{reading == null ? 'Unavailable' : `${reading.toLocaleString('en-AU', { maximumFractionDigits: 1 })}%`}</span></div>
    {reading != null && <progress value={reading} max={100} aria-label={name}/>}
    {detail && <small>{detail}</small>}</div>
}
