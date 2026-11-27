import { useEffect, useState, type FormEvent, type ReactNode } from 'react'
import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'
import { Activity, CalendarClock, Check, ChevronLeft, ChevronRight, ChevronsLeft, CircuitBoard, Clock3, Code2,
  LayoutDashboard, LogOut, Menu, Orbit, RadioTower, ServerCog, X } from 'lucide-react'
import { api, ApiError } from './api'
import { OverviewPage, SystemPage } from './Overview'
import { ActivityPage, AutomationsPage, EventsPage } from './Workflows'
import { DeveloperPage } from './Developer'

const nav = [
  { name: 'Overview', path: 'overview', icon: LayoutDashboard, subtitle: 'Track execution activity, scheduled work and service health.' },
  { name: 'Activity', path: 'activity', icon: Activity, subtitle: 'Inspect execution results, timing and logs.' },
  { name: 'Automations', path: 'automations', icon: CircuitBoard, subtitle: 'Create rules, manage triggers and run tasks on demand.' },
  { name: 'Events', path: 'events', icon: RadioTower, subtitle: 'Inspect incoming events and the executions they queued.' },
  { name: 'Developer', path: 'developer', icon: Code2, subtitle: 'Run local coding tasks and compare benchmark attempts.' },
  { name: 'System', path: 'system', icon: ServerCog, subtitle: 'Monitor your local stack and hardware.' },
] as const

function locationState() {
  const [path, id, detail] = window.location.hash.slice(1).split('/')
  return { page: nav.find(item => item.path === path) ?? nav[0], id, detail }
}

export const navigate = (path: string, id?: string) => { window.location.hash = id ? `${path}/${id}` : path }

export function App() {
  const [auth, setAuth] = useState<boolean>()
  const [connectionError, setConnectionError] = useState('')
  const [location, setLocation] = useState(locationState)
  const [collapsed, setCollapsed] = useState(false)
  const [mobile, setMobile] = useState(false)
  const [live, setLive] = useState(false)
  const [version, setVersion] = useState(0)
  const [notice, setNotice] = useState('')
  const refresh = () => setVersion(v => v + 1)
  function session() {
    setConnectionError('')
    api('/session').then(() => setAuth(true)).catch(error => {
      setAuth(false)
      if (!(error instanceof ApiError) || error.status !== 401) setConnectionError('The ORION backend is unreachable.')
    })
  }

  useEffect(() => {
    session()
    const signedOut = () => setAuth(false)
    const change = () => { setLocation(locationState()); setMobile(false) }
    window.addEventListener('orion-signout', signedOut)
    window.addEventListener('hashchange', change)
    return () => {
      window.removeEventListener('orion-signout', signedOut)
      window.removeEventListener('hashchange', change)
    }
  }, [])

  useEffect(() => {
    if (!notice) return
    const timer = window.setTimeout(() => setNotice(''), 4500)
    return () => window.clearTimeout(timer)
  }, [notice])

  useEffect(() => {
    if (!auth) return
    const hub = new HubConnectionBuilder().withUrl('/live')
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: () => 4000 }).configureLogging(LogLevel.Warning).build()
    let disposed = false
    let timer: number | undefined
    hub.on('Changed', refresh)
    hub.onreconnecting(() => { if (!disposed) setLive(false) })
    hub.onreconnected(() => { if (!disposed) { setLive(true); refresh() } })
    const start = () => hub.start().then(() => { if (!disposed) { setLive(true); refresh() } })
      .catch(() => { if (!disposed) timer = window.setTimeout(start, 4000) })
    void start()
    const polling = window.setInterval(() => { if (hub.state !== 'Connected') refresh() }, 8000)
    return () => { disposed = true; window.clearTimeout(timer); window.clearInterval(polling); void hub.stop() }
  }, [auth])

  if (auth === undefined) return <main className="login"><div className="brand"><Orbit /> ORION</div><p>Connecting to ORION…</p></main>
  if (!auth) return <Login onLogin={() => setAuth(true)} connectionError={connectionError} retry={session} />
  const { page, id, detail } = location
  const action = (message: string) => { refresh(); setNotice(message) }

  return <div className={`app-shell ${collapsed ? 'sidebar-small' : ''}`}>
    {mobile && <button className="screen-overlay" aria-label="Close navigation" onClick={() => setMobile(false)} />}
    <aside className={`sidebar ${mobile ? 'mobile-open' : ''}`}>
      <a className="brand" href="#overview" aria-label="ORION overview"><span className="brand-mark"><Orbit size={25} /></span>
        <span className="sidebar-text"><strong>ORION</strong><small>Personal AI operations</small></span></a>
      <nav aria-label="Main navigation">
        {nav.map(item => <a key={item.path} href={`#${item.path}`} title={item.name}
          aria-current={page.path === item.path ? 'page' : undefined} className={page.path === item.path ? 'selected' : ''}>
          <item.icon size={19} strokeWidth={1.8} /><span className="sidebar-text">{item.name}</span></a>)}
      </nav>
      <div className="sidebar-bottom">
        <button className="nav-button" onClick={() => void api('/session/logout', 'POST').then(() => { setLive(false); setAuth(false) })
          .catch((error: Error) => setNotice(error.message))} title="Sign out"><LogOut size={18} /><span className="sidebar-text">Sign out</span></button>
        <button className="nav-button collapse" onClick={() => setCollapsed(!collapsed)} title={collapsed ? 'Expand sidebar' : 'Collapse sidebar'}>
          {collapsed ? <ChevronRight size={19} /> : <ChevronsLeft size={19} />}<span className="sidebar-text">Collapse sidebar</span></button>
      </div>
    </aside>
    <div className="work-area">
      <header className="topbar">
        <div className="flex items-center gap-3"><button className="icon-button mobile-menu" aria-label="Open navigation" onClick={() => setMobile(true)}><Menu size={20} /></button>
          <span className="top-current">{page.name}</span></div>
        <div className="flex items-center gap-4"><span className="timezone"><Clock3 size={14} /> Australia/Sydney</span>
          <span className={`live ${live ? 'is-live' : ''}`}><i />{live ? 'Live updates' : 'Reconnecting'}</span></div>
      </header>
      <main className="workspace">
        <div className="page-title"><div><h1>{page.name}</h1><p>{page.subtitle}</p></div>
          {page.path === 'overview' && <a className="button secondary" href="#automations"><CalendarClock size={16} /> Manage automations</a>}
        </div>
        {page.path === 'overview' && <OverviewPage version={version}/>}
        {page.path === 'activity' && <ActivityPage version={version} selected={id} notify={action}/>}
        {page.path === 'automations' && <AutomationsPage version={version} selected={id} notify={action}/>}
        {page.path === 'events' && <EventsPage version={version} selected={id} notify={action}/>}
        {page.path === 'developer' && <DeveloperPage version={version} view={id} selected={detail} notify={action}/>}
        {page.path === 'system' && <SystemPage version={version}/>}
      </main>
    </div>
    {notice && <div className="toast" role="status"><Check size={16} />{notice}<button className="icon-button" onClick={() => setNotice('')} aria-label="Dismiss"><X size={16}/></button></div>}
  </div>
}

function Login({ onLogin, connectionError, retry }: { onLogin: () => void; connectionError: string; retry: () => void }) {
  const [key, setKey] = useState('')
  const [error, setError] = useState('')
  const [working, setWorking] = useState(false)
  async function signIn(event: FormEvent) {
    event.preventDefault()
    setWorking(true); setError('')
    try { await api('/session', 'POST', { key }); onLogin() }
    catch (err) { setError(err instanceof ApiError ? err.message : 'The ORION backend is unreachable.') }
    finally { setWorking(false) }
  }
  return <main className="login"><form className="panel login-panel" onSubmit={signIn}>
    <div className="brand"><span className="brand-mark"><Orbit size={28} /></span>
      <span><strong>ORION</strong><small>Personal AI operations</small></span></div>
    <h1>Sign in</h1><p>Use the dashboard key from your local ORION configuration.</p>
    <label className="field">Dashboard key<input autoFocus type="password" value={key} onChange={event => setKey(event.target.value)} autoComplete="current-password" required /></label>
    {(error || connectionError) && <div className="message error" role="alert">{error || connectionError}</div>}
    <button className="button primary" disabled={working}>{working ? 'Signing in…' : 'Sign in'}</button>
    {connectionError && <button type="button" onClick={retry} className="button secondary">Check connection</button>}
  </form></main>
}

export function Panel({ title, subtitle, action, children }: {title: string; subtitle?: string; action?: ReactNode; children: ReactNode}) {
  return <section className="panel"><header className="panel-header"><div><h2>{title}</h2>{subtitle && <p>{subtitle}</p>}</div>{action}</header>{children}</section>
}

export const Badge = ({ value }: { value: string }) => <span className={`badge badge-${value.toLowerCase().replaceAll(' ', '-')}`}><i />{value}</span>
export const Empty = ({ children }: { children: ReactNode }) => <div className="empty">{children}</div>
export const ErrorBox = ({ error }: { error?: string }) => error ? <div className="message error" role="alert">{error}</div> : null

export function Pagination({ page, size, total, setPage }: {page: number; size: number; total: number; setPage: (page: number) => void}) {
  const pages = Math.max(1, Math.ceil(total / size))
  return <footer className="pagination"><span>{total ? `${(page - 1) * size + 1}–${Math.min(page * size, total)} of ${total}` : '0 results'}</span>
    <div><button className="icon-button" aria-label="Previous page" disabled={page <= 1} onClick={() => setPage(page - 1)}><ChevronLeft size={17}/></button>
      <span>{page} / {pages}</span>
      <button className="icon-button" aria-label="Next page" disabled={page >= pages} onClick={() => setPage(page + 1)}><ChevronRight size={17}/></button></div>
  </footer>
}
