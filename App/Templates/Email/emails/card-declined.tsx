import { Heading, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { CallToAction, TextCallToAction } from './lib/call-to-action';

interface CardDeclinedEmailProps {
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
  // CARD-V1 D2: empty when this card already used its one "I have updated my card"
  reactivateUrl: string;
  manageCardUrl: string;
}

const body = {
  fontSize: '18px',
  color: '#111827',
  lineHeight: '1.75',
  margin: '0 0 24px 0',
  fontWeight: '500',
} as const;

// The "I have updated my card" button is wrapped in Handlebars conditionals so the
// API can leave it out (D2). The markers are plain text nodes inside one <div>.
export const CardDeclinedEmail = ({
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
  reactivateUrl = '{{ reactivateUrl }}',
  manageCardUrl = '{{ manageCardUrl }}',
}: CardDeclinedEmailProps) => {
  const subject = `Your card was declined: your ${brandName} booking is paused`;
  const previewText = `Hi ${userName}, we found a seat but your card was declined. Nothing was charged.`;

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
        Your card was declined, {userName}
      </Heading>

      <Text style={body}>
        We found a seat for your {bookingTime} {direction} train on {bookingDate}, but your card ••{cardLast4} was
        declined, so we could not buy it. Your booking is paused and keeps its place in the queue.{' '}
        <strong>Nothing was charged.</strong>
      </Text>

      <Text style={body}>
        All your waiting bookings are paused until your card works again. Booking ID: {bookingId}.
      </Text>

      <div>
        {'{{#if hasReactivate}}'}
        <CallToAction href={reactivateUrl} text="I have updated my card" />
        {'{{/if}}'}
      </div>

      <TextCallToAction href={manageCardUrl} text="Manage your card" />
    </EmailLayout>
  );
};

// Preview props for development
CardDeclinedEmail.PreviewProps = {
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
  reactivateUrl: 'https://snatcherseal.example/card/updated?t=preview',
  manageCardUrl: 'https://snatcherseal.example/payment-methods',
} as CardDeclinedEmailProps;

export default CardDeclinedEmail;
