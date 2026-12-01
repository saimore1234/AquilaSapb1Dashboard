export default function PpcTabs({ value, onChange, tabs }: { value: string; onChange: (key: string) => void; tabs: [string, string][] }) {
  return (
    <div role="tablist" className="flex flex-wrap gap-1 border-b border-border">
      {tabs.map(([key, label]) => (
        <button key={key} role="tab" aria-selected={value === key} onClick={() => onChange(key)}
          className={`px-3 py-2 text-sm font-medium border-b-2 -mb-px focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-brand-500 ${value === key ? 'border-brand-600 text-ink-primary' : 'border-transparent text-ink-secondary hover:text-ink-primary'}`}>
          {label}
        </button>
      ))}
    </div>
  );
}
