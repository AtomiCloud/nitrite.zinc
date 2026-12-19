import { H1, P, SupportContact } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { BookingDetails, RefundInfo } from './lib/booking-details';

interface BookingDuplicateEmailProps {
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
  duplicateDate: string;
}

export const BookingDuplicateEmail = ({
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
  duplicateDate = '{{ duplicateDate }}',
}: BookingDuplicateEmailProps) => {
  const subject = 'Duplicate Booking Refunded';
  const previewText = `Hi ${userName}, we found a duplicate ticket for this trip and refunded this booking.`;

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
      <H1>Duplicate Booking Refunded, {userName}</H1>

      <P>
        While processing this booking we found that you already have a ticket for the same trip — booked through another
        channel or as a duplicate request. To avoid charging you twice, we've cancelled this booking and refunded it in
        full to your wallet as {brandName} credits.
      </P>

      <BookingDetails
        bookingId={bookingId}
        status="Duplicate"
        direction={direction}
        bookingDate={bookingDate}
        bookingTime={bookingTime}
        refundDate={duplicateDate}
      />

      <RefundInfo
        refundType="Full Refund"
        refundStatus="Instant"
        refundMethod={`${brandName} Credits`}
        withdrawalAvailable={true}
        variant="green"
      />

      <P>
        <strong>Think this is a mistake?</strong>
        <br />
        If you did <em>not</em> already have a ticket for this trip, please contact us at{' '}
        <SupportContact supportEmail={supportEmail} baseUrl={baseUrl} /> and we'll make it right straight away.
      </P>

      <P>Thanks for using {brandName}.</P>
    </EmailLayout>
  );
};

// Preview props for development
BookingDuplicateEmail.PreviewProps = {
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
  duplicateDate: 'Friday, December 22, 2024',
} as BookingDuplicateEmailProps;

export default BookingDuplicateEmail;
