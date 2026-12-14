import { Heading, Text } from '@react-email/components';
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

const body = {
  fontSize: '18px',
  color: '#111827',
  lineHeight: '1.75',
  margin: '0 0 24px 0',
  fontWeight: '500',
} as const;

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
      <Heading
        as="h1"
        style={{
          fontSize: '28px',
          fontWeight: 'bold',
          color: '#111827',
          margin: '0 0 24px 0',
          lineHeight: '1.2',
        }}
      >
        Your refund is on its way, {userName}
      </Heading>

      <Text style={body}>
        KTMB confirmed the cancellation of your {bookingTime} {direction} train on {bookingDate}. We sent a refund of{' '}
        <strong>S${refundAmount}</strong> to your card ••{cardLast4}.
      </Text>

      <Text style={body}>Banks usually show it within 5-10 business days. Booking ID: {bookingId}.</Text>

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
