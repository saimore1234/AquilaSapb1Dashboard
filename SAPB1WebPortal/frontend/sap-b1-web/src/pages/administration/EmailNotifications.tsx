import Tabs, { type TabItem } from '../../components/ui/Tabs';
import ManagerMappingTab from '../../components/admin/notifications/ManagerMappingTab';
import UserEmailsTab from '../../components/admin/notifications/UserEmailsTab';
import SafeguardsTab from '../../components/admin/notifications/SafeguardsTab';
import PreviewTestTab from '../../components/admin/notifications/PreviewTestTab';
import { useAuth } from '../../context/AuthContext';

export default function EmailNotificationsPage() {
  const { hasPermission } = useAuth();
  const can = (action: string) => hasPermission('Notification', undefined, action);

  const tabs: TabItem[] = [
    ...(can('SettingsManage') ? [
      { key: 'managers', label: 'Manager Mapping', content: <ManagerMappingTab /> },
      { key: 'users', label: 'User Emails', content: <UserEmailsTab /> },
      { key: 'safeguards', label: 'Safeguard Settings', content: <SafeguardsTab /> }
    ] : []),
    ...(can('Test') ? [{ key: 'preview', label: 'Preview & Test', content: <PreviewTestTab /> }] : [])
  ];

  return (
    <div className="space-y-4">
      <div>
        <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary">Email Notifications</h1>
        <p className="text-sm text-ink-secondary mt-0.5">Who may receive notifications, and what they would receive. No notifications are sent yet.</p>
      </div>
      {tabs.length ? <Tabs tabs={tabs} /> : <div className="card text-sm text-ink-secondary">Your login can view notification rules but cannot manage recipients or run previews.</div>}
    </div>
  );
}
