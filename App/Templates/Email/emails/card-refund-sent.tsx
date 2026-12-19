import { H1, P } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { TextCallToAction } from './lib/call-to-action';

interface CardRefundSentEmailProps {
  baseUrl: string;
  brandName: string;
  logoUrl: string;
  tagline: string;
  userName: string;
  userEmail: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  bookingId: string;
  direction: string;
  bookingDate: string;
  bookingTime: string;
  cardLast4: string;
  refundAmount: string;
}

export const CardRefundSentEmail = ({
  baseUrl = '{{ baseUrl }}',
  brandName = '{{ brandName }}',
  logoUrl = '{{ logoUrl }}',
  tagline = '{{ tagline }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  supportEmail = '{{ supportEmail }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  bookingId = '{{ bookingId }}',
  direction = '{{ direction }}',
  bookingDate = '{{ bookingDate }}',
  bookingTime = '{{ bookingTime }}',
  cardLast4 = '{{ cardLast4 }}',
  refundAmount = '{{ refundAmount }}',
}: CardRefundSentEmailProps) => {
  const subject = `${brandName} - Your refund is on its way`;
  const previewText = `Hi ${userName}, your refund of S$${refundAmount} was sent to your card.`;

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
      <H1>Your refund is on its way, {userName}</H1>

      <P>
        KTMB confirmed the cancellation of your {bookingTime} {direction} train on {bookingDate}. We sent a refund of{' '}
        <strong>S${refundAmount}</strong> to your card ••{cardLast4}.
      </P>

      <P>Banks usually show it within 5-10 business days. Booking ID: {bookingId}.</P>

      <TextCallToAction href={`${baseUrl}/payment-methods`} text="Manage your card" />
    </EmailLayout>
  );
};

// Preview props for development
CardRefundSentEmail.PreviewProps = {
  baseUrl: 'https://snatcherseal.example', // TODO(snatcherseal): real domain
  brandName: 'SnatcherSeal',
  logoUrl: 'https://snatcherseal.example/logo.png', // TODO(snatcherseal): real logo
  tagline: 'Never miss a KTMB train ticket',
  telegramUrl: 'https://t.me/snatcherseal',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@snatcherseal.example',
  userName: 'John Doe',
  userEmail: 'john@example.com',
  bookingId: 'BB123456789',
  direction: 'Singapore → Johor Bahru',
  bookingDate: 'Saturday, December 23, 2026',
  bookingTime: '08:30',
  cardLast4: '4242',
  refundAmount: '18.00',
} as CardRefundSentEmailProps;

export default CardRefundSentEmail;
