import { H1, P, Panel, Bullets } from './lib/ui';
import { EmailLayout } from './lib/layout';

// Generalized fee announcement: works for withdrawal AND deposit fees,
// flat + percentage, scheduled or immediate, introduction or removal.
// The C# service composes the full sentences (changeLine/deductLine/
// effectiveLine/reasoning) so this template needs no conditionals.
interface FeeAnnouncementEmailProps {
  baseUrl: string;
  brandName: string;
  logoUrl: string;
  tagline: string;
  userName: string;
  userEmail: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  // "withdrawal" | "deposit"
  feeKind: string;
  // why the fee is changing — customizable by the admin sending it
  reasoning: string;
  // e.g. "A 4% + SGD 1.00 fee will apply to all wallet withdrawals"
  changeLine: string;
  // e.g. "The fee is deducted from the withdrawn amount"
  deductLine: string;
  // e.g. "This change is effective immediately" / "takes effect on ..."
  effectiveLine: string;
}

export const FeeAnnouncementEmail = ({
  baseUrl = '{{ baseUrl }}',
  brandName = '{{ brandName }}',
  logoUrl = '{{ logoUrl }}',
  tagline = '{{ tagline }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  supportEmail = '{{ supportEmail }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  feeKind = '{{ feeKind }}',
  reasoning = '{{ reasoning }}',
  changeLine = '{{ changeLine }}',
  deductLine = '{{ deductLine }}',
  effectiveLine = '{{ effectiveLine }}',
}: FeeAnnouncementEmailProps) => {
  const subject = `An Important Update on ${feeKind} fees`;
  const previewText = `Hi ${userName}, an important update about your ${brandName} wallet.`;

  return (
    <EmailLayout
      baseUrl={baseUrl}
      brandName={brandName}
      logoUrl={logoUrl}
      tagline={tagline}
      supportEmail={supportEmail}
      whatsappUrl={whatsappUrl}
      telegramUrl={telegramUrl}
      subject={subject}
      previewText={previewText}
      userEmail={userEmail}
    >
      <H1>An Important Update on your Wallet, {userName}</H1>

      <P>
        We're writing to let you know about a change to the {feeKind} fees on your {brandName} wallet. We don't make
        changes like this lightly, and we want to be upfront about why.
      </P>

      <P>{reasoning}</P>

      <Panel tone="info" title="What's changing">
        <Bullets items={[<strong key="c">{changeLine}</strong>, deductLine, effectiveLine]} />
      </Panel>

      <P>
        Nothing else changes: your credits, bookings and refunds all work exactly as before, and using your wallet
        balance for bookings stays free.
      </P>

      <P>
        We're sorry for any inconvenience this causes. This step is necessary to keep {brandName} sustainable and fair
        for everyone.
      </P>

      <P>
        If you have any questions, our support team is happy to help. Thank you for your understanding and for being
        part of {brandName}.
      </P>
    </EmailLayout>
  );
};

// Preview props for development
FeeAnnouncementEmail.PreviewProps = {
  baseUrl: 'https://snatcherseal.example', // TODO(nitrite): real domain
  brandName: 'SnatcherSeal',
  logoUrl: 'https://snatcherseal.example/logo.png', // TODO(nitrite): real logo
  tagline: 'Never miss a KTMB train ticket',
  telegramUrl: 'https://t.me/snatcherseal',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@snatcherseal.example',
  userName: 'John Doe',
  userEmail: 'john@example.com',
  feeKind: 'withdrawal',
  reasoning:
    "Recently, we've seen widespread abuse of our wallet system, with large sums being deposited and withdrawn purely to churn funds through the platform. To protect the platform and the community of genuine travelers who use it, we're introducing a small fee on withdrawals.",
  changeLine: 'A 4% + SGD 1.00 fee will apply to all wallet withdrawals',
  deductLine: 'The fee is deducted from the withdrawn amount',
  effectiveLine: 'This change takes effect on 1 August 2026, 8:00 AM SGT',
} as FeeAnnouncementEmailProps;

export default FeeAnnouncementEmail;
