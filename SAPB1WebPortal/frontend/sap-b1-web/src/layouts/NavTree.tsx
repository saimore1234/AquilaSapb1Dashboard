import { useEffect, useState } from 'react';
import { NavLink, useLocation } from 'react-router-dom';
import { ChevronDown } from 'lucide-react';
import type { NavChild, NavItem } from './navigation';

const read = (key: string): string[] => {
  try { return JSON.parse(localStorage.getItem(key) ?? '[]'); } catch { return []; }
};

const holds = (child: NavChild, path: string) => path === child.to || (!child.end && path.startsWith(`${child.to}/`));

/** The pages of one menu item. Pages with a `group` sit under an expandable heading; the rest stay flat. */
export default function NavTree({ item, onNavigate }: { item: NavItem; onNavigate: () => void }) {
  const { pathname } = useLocation();
  const storageKey = `nav.open.${item.key}`;
  const children = item.children ?? [];
  const planned = item.planned ?? [];
  const active = children.find((c) => holds(c, pathname))?.group;
  const [open, setOpen] = useState<string[]>(() => [...new Set([...read(storageKey), ...(active ? [active] : [])])]);

  // the group of the page being looked at is always opened
  useEffect(() => { if (active) setOpen((o) => (o.includes(active) ? o : [...o, active])); }, [pathname, active]);
  useEffect(() => { try { localStorage.setItem(storageKey, JSON.stringify(open)); } catch { /* private mode: not remembered */ } }, [open, storageKey]);

  const link = (child: NavChild) => (
    <NavLink key={child.to} to={child.to} end={child.end} onClick={onNavigate}
      className={({ isActive }) => `block px-3 py-1.5 text-sm rounded-lg transition-colors ${isActive ? 'bg-white/10 text-white font-medium' : 'text-white/65 hover:bg-white/5 hover:text-white'}`}>
      {child.label}
    </NavLink>
  );
  const groups = [...new Set([...children.map((c) => c.group), ...planned.map((p) => p.group)].filter(Boolean) as string[])];

  return (
    <div className="ml-[26px] mt-0.5 space-y-0.5 border-l border-white/10 pl-2">
      {children.filter((c) => !c.group).map(link)}
      {groups.map((group) => {
        const isOpen = open.includes(group);
        return (
          <div key={group}>
            <button type="button" aria-expanded={isOpen} onClick={() => setOpen((o) => (isOpen ? o.filter((g) => g !== group) : [...o, group]))}
              className={`w-full flex items-center justify-between gap-2 px-3 py-1.5 text-sm rounded-lg text-left hover:bg-white/5 ${group === active ? 'text-white font-medium' : 'text-white/75'}`}>
              <span className="truncate">{group}</span>
              <ChevronDown className={`h-3.5 w-3.5 shrink-0 transition-transform ${isOpen ? 'rotate-180' : ''}`} />
            </button>
            {isOpen && (
              <div className="ml-3 border-l border-white/10 pl-1">
                {children.filter((c) => c.group === group).map(link)}
                {planned.filter((p) => p.group === group).map((p) => (
                  <div key={p.label} aria-disabled="true" title="Not built yet" className="flex items-center justify-between gap-2 px-3 py-1.5 text-sm text-white/35 cursor-default">
                    <span className="truncate">{p.label}</span>
                    <span className="text-[9px] font-semibold uppercase bg-white/10 px-1 rounded shrink-0">Not built</span>
                  </div>
                ))}
              </div>
            )}
          </div>
        );
      })}
    </div>
  );
}
