import { H1, P } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { BookingDetails, RefundInfo } from './lib/booking-details';

interface BookingCancelledEmailProps {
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
  cancellationDate: string;
}

export const BookingCancelledEmail = ({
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
  cancellationDate = '{{ cancellationDate }}',
}: BookingCancelledEmailProps) => {
  const subject = 'Booking Cancelled - Refund Processed';
  const previewText = `Hi ${userName}, your booking has been cancelled and refund processed.`;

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
      <H1>Booking Cancelled, {userName}</H1>

      <P>
        We've successfully cancelled your booking as requested. Your refund has been instantly credited to your wallet
        as {brandName} credits.
      </P>

      <BookingDetails
        bookingId={bookingId}
        status="Cancelled"
        direction={direction}
        bookingDate={bookingDate}
        bookingTime={bookingTime}
        cancellationDate={cancellationDate}
      />

      <RefundInfo
        refundType="Full Refund"
        refundStatus="Instant"
        refundMethod={`${brandName} Credits`}
        withdrawalAvailable={true}
        variant="green"
      />

      <P>
        <strong>Your credits are ready!</strong>
        <br />
        • Use credits for future bookings instantly
        <br />
        • Withdraw credits to your bank account anytime
        <br />• Credits never expire - use them when you're ready
      </P>

      <P>Thanks for using {brandName}. We hope to serve you again soon!</P>
    </EmailLayout>
  );
};

// Preview props for development
BookingCancelledEmail.PreviewProps = {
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
  cancellationDate: 'Friday, December 22, 2024',
} as BookingCancelledEmailProps;

export default BookingCancelledEmail;
