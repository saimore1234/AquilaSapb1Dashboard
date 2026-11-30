import Tabs, { type TabItem } from '../../components/ui/Tabs';
import ManagerMappingTab from '../../components/admin/notifications/ManagerMappingTab';
import UserEmailsTab from '../../components/admin/notifications/UserEmailsTab';
import SafeguardsTab from '../../components/admin/notifications/SafeguardsTab';
import PreviewTestTab from '../../components/admin/notifications/PreviewTestTab';
import QueueTab from '../../components/admin/notifications/QueueTab';
import DeliveryLogsTab from '../../components/admin/notifications/DeliveryLogsTab';
import DetectionTab from '../../components/admin/notifications/DetectionTab';
import RuleBuilderTab from '../../components/admin/notifications/RuleBuilderTab';
import DashboardTab from '../../components/admin/notifications/DashboardTab';
import { useAuth } from '../../context/AuthContext';

export default function EmailNotificationsPage() {
  const { hasPermission } = useAuth();
  const can = (action: string) => hasPermission('Notification', undefined, action);

  const tabs: TabItem[] = [
    ...(can('QueueView') ? [{ key: 'dashboard', label: 'Dashboard', content: <DashboardTab /> }] : []),
    ...(can('View') ? [{ key: 'rules', label: 'Rules', content: <RuleBuilderTab /> }] : []),
    ...(can('SettingsManage') ? [
      { key: 'managers', label: 'Manager Mapping', content: <ManagerMappingTab /> },
      { key: 'users', label: 'User Emails', content: <UserEmailsTab /> },
      { key: 'safeguards', label: 'Safeguard Settings', content: <SafeguardsTab /> }
    ] : []),
    ...(can('Test') ? [{ key: 'preview', label: 'Preview & Test', content: <PreviewTestTab /> }] : []),
    ...(can('QueueView') ? [
      { key: 'queue', label: 'Queue', content: <QueueTab key="queue" view="queue" /> },
      { key: 'detection', label: 'Detection', content: <DetectionTab /> }
    ] : []),
    ...(can('HistoryView') ? [{ key: 'history', label: 'History', content: <QueueTab key="history" view="history" /> }] : []),
    ...(can('LogsView') ? [{ key: 'logs', label: 'Delivery Logs', content: <DeliveryLogsTab /> }] : [])
  ];

  return (
    <div className="space-y-4">
      <div>
        <h1 className="text-xl sm:text-2xl font-semibold text-ink-primary">Email Notifications</h1>
        <p className="text-sm text-ink-secondary mt-0.5">Who may receive notifications, what they would receive, and what happened to each message. Production sending is not available yet.</p>
      </div>
      {tabs.length ? <Tabs tabs={tabs} /> : <div className="card text-sm text-ink-secondary">Your login cannot view notification rules, manage recipients, run previews or see messages.</div>}
    </div>
  );
}
