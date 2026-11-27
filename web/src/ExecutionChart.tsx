import { Area, AreaChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts'
import type { Overview } from './api'

export default function ExecutionChart({ data }: { data: Overview['chart'] }) {
  return (
    <ResponsiveContainer width="100%" height="100%" minWidth={0} minHeight={200}>
      <AreaChart data={data} margin={{ left: -22, right: 12, top: 14, bottom: 5 }}>
        <defs><linearGradient id="activity-fill" x1="0" x2="0" y1="0" y2="1">
          <stop offset="0%" stopColor="#58a7ff" stopOpacity={0.32}/><stop offset="100%" stopColor="#58a7ff" stopOpacity={0.02}/>
        </linearGradient></defs>
        <CartesianGrid stroke="#202c3e" strokeDasharray="4 4" vertical={false}/>
        <XAxis dataKey="date" axisLine={false} tickLine={false} tickMargin={10} minTickGap={17}
          tick={{ fill: '#95a5bb', fontSize: 11 }} tickFormatter={value => `${value.slice(8)}/${value.slice(5, 7)}`}/>
        <YAxis axisLine={false} tickLine={false} tick={{ fill: '#95a5bb', fontSize: 11 }}
          allowDecimals={false} domain={[0, (maximum: number) => Math.max(4, maximum)]}/>
        <Tooltip contentStyle={{ background: '#161f2f', border: '1px solid #293950', borderRadius: 8 }}
          labelStyle={{ color: '#e2ebf8' }} cursor={{ stroke: '#667d99' }}/>
        <Area type="monotone" dataKey="total" name="Runs" stroke="#65b7ff" strokeWidth={2.3} fill="url(#activity-fill)" isAnimationActive={false}/>
        <Area type="monotone" dataKey="failed" name="Failed or interrupted" stroke="#ef879a" strokeWidth={1.5} fill="none" isAnimationActive={false}/>
      </AreaChart>
    </ResponsiveContainer>
  )
}
