import { H1, P } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { BookingDetails, RefundInfo } from './lib/booking-details';

interface BookingRefundedEmailProps {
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
  refundDate: string;
}

export const BookingRefundedEmail = ({
  baseUrl = '{{ baseUrl }}',
  brandName = '{{ brandName }}',
  logoUrl = '{{ logoUrl }}',
  tagline = '{{ tagline }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  supportEmail = '{{ supportEmail }}',
  bookingId = '{{ bookingId }}',
  direction = '{{ direction }}',
  bookingDate = '{{ bookingDate }}',
  bookingTime = '{{ bookingTime }}',
  refundDate = '{{ refundDate }}',
}: BookingRefundedEmailProps) => {
  const subject = 'Booking Refunded - Payment Returned';
  const previewText = `Hi ${userName}, we've processed a full refund for your booking.`;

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
      <H1>Refund Processed, {userName}</H1>

      <P>
        We've processed a full refund for your booking due to system processing issues. Your refund has been instantly
        credited to your wallet as {brandName} credits. We apologize for any inconvenience this may have caused.
      </P>

      <BookingDetails
        bookingId={bookingId}
        status="Refunded"
        direction={direction}
        bookingDate={bookingDate}
        bookingTime={bookingTime}
        refundDate={refundDate}
      />

      <RefundInfo
        refundType="Full Refund"
        refundStatus="Instant"
        refundMethod={`${brandName} Credits`}
        withdrawalAvailable={true}
        variant="blue"
      />

      <P>
        <strong>Your credits are ready!</strong>
        <br />
        • Use credits for future bookings instantly
        <br />
        • Withdraw credits to your bank account anytime
        <br />• Credits never expire - use them when you're ready
      </P>

      <P>
        <strong>Our commitment:</strong>
        <br />
        We're continuously improving our platform to prevent such issues. Your satisfaction is our priority, and we
        appreciate your patience and understanding.
      </P>

      <P>Thank you for giving us the opportunity to make this right. We look forward to serving you better!</P>
    </EmailLayout>
  );
};

// Preview props for development
BookingRefundedEmail.PreviewProps = {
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
  refundDate: 'Friday, December 22, 2024',
} as BookingRefundedEmailProps;

export default BookingRefundedEmail;
