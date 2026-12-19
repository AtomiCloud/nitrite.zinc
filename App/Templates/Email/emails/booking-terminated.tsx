import { H1, P, Panel, Small, A } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { BookingDetails, RefundInfo } from './lib/booking-details';

interface BookingTerminatedEmailProps {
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
  terminationDate: string;
  // CARD-V1: a card booking is refunded to the card, not credited to the wallet
  isCard: string;
  cardLast4: string;
  refundAmount: string;
}

export const BookingTerminatedEmail = ({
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
  terminationDate = '{{ terminationDate }}',
  isCard = '{{ isCard }}',
  cardLast4 = '{{ cardLast4 }}',
  refundAmount = '{{ refundAmount }}',
}: BookingTerminatedEmailProps) => {
  const subject = 'Booking Terminated - Partial Refund Processed';
  const previewText = `Hi ${userName}, your booking has been terminated with partial refund.`;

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
      <H1>Booking Terminated, {userName}</H1>

      <div>
        {'{{#if isCard}}'}
        <P>
          Your booking has been terminated as requested. Refund of S${refundAmount} will go to your card ••{cardLast4}{' '}
          once KTMB confirms the cancellation. We will email you again when the refund is sent. Usually it shows on your
          statement within 5-10 business days.
        </P>
        {'{{else}}'}
        <P>
          Your booking has been terminated as requested. According to our cancellation policy, a partial refund has been
          instantly credited to your wallet as {brandName} credits.
        </P>
        {'{{/if}}'}
      </div>

      <BookingDetails
        bookingId={bookingId}
        status="Terminated"
        direction={direction}
        bookingDate={bookingDate}
        bookingTime={bookingTime}
        terminationDate={terminationDate}
      />

      <div>
        {'{{#unless isCard}}'}
        <RefundInfo
          refundType="Partial Refund (Per Policy)"
          refundStatus="Instant"
          refundMethod={`${brandName} Credits`}
          withdrawalAvailable={true}
          variant="yellow"
        />
        {'{{/unless}}'}
      </div>

      <Panel tone="info" title="ℹ️ Important Information">
        <strong>Cancellation Policy:</strong> Bookings terminated after confirmation are subject to our cancellation
        policy. The refund amount is calculated based on the time between termination and original departure time.{' '}
        <A href={baseUrl + '/policy'}>Learn more about our policy</A>.
      </Panel>

      <P>
        <strong>Need assistance?</strong>
        <br />
        If you have any questions about your termination or refund, our customer support team is ready to help. You can
        also view detailed policy information on our website.
      </P>

      <P>
        We understand plans can change, and we're here to help make it as smooth as possible. Thank you for choosing{' '}
        {brandName}!
      </P>
    </EmailLayout>
  );
};

// Preview props for development
BookingTerminatedEmail.PreviewProps = {
  baseUrl: 'https://snatcherseal.example', // TODO(nitrite): real domain
  brandName: 'SnatcherSeal',
  logoUrl: 'https://snatcherseal.example/logo.png', // TODO(nitrite): real logo
  tagline: 'Never miss a KTMB train ticket',
  telegramUrl: 'https://t.me/snatcherseal',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@snatcherseal.example',
  userName: 'John Doe',
  userEmail: 'john@example.com',
  bookingId: 'BB123456789',
  direction: 'Singapore → Johor Bahru',
  bookingDate: 'Saturday, December 23, 2024',
  bookingTime: '08:30',
  terminationDate: 'Friday, December 22, 2024',
  isCard: '',
  cardLast4: '4242',
  refundAmount: '18.00',
} as BookingTerminatedEmailProps;

export default BookingTerminatedEmail;
