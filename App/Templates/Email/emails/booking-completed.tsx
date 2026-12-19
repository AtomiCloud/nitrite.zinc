import { H1, P, Panel, Steps } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { BookingDetails } from './lib/booking-details';
import { CallToAction } from './lib/call-to-action';

interface BookingCompletedEmailProps {
  userName: string;
  userEmail: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  bookingId: string;
  direction: string;
  bookingDate: string;
  bookingTime: string;
  ticketNumber?: string;
  bookingNumber?: string;
  baseUrl: string;
  brandName: string;
  logoUrl: string;
  tagline: string;
}

export const BookingCompletedEmail = ({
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
  ticketNumber = '{{ ticketNumber }}',
  bookingNumber = '{{ bookingNumber }}',
}: BookingCompletedEmailProps) => {
  const subject = '🎉 Booking Confirmed - Your Journey is Ready!';
  const previewText = `Great news ${userName}! Your booking has been confirmed and you're all set.`;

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
      <H1>🎉 Great news, {userName}!</H1>

      <P>We've successfully secured your tickets - no more queue and crowd stress!</P>

      <BookingDetails
        bookingId={bookingId}
        status="Confirmed"
        direction={direction}
        bookingDate={bookingDate}
        bookingTime={bookingTime}
        ticketNumber={ticketNumber}
        bookingNumber={bookingNumber}
      />

      <CallToAction href={`${baseUrl}/bookings/${bookingId}`} text="View My Tickets" emoji="🎫" />

      <Panel tone="success" title="✅ What's next?">
        <Steps
          items={[
            'Save this confirmation email for your records',
            'Arrive at the station 20 minutes before departure',
            'Contact us if you are unsure or worried about anything',
          ]}
        />
      </Panel>
    </EmailLayout>
  );
};

// Preview props for development
BookingCompletedEmail.PreviewProps = {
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
  ticketNumber: 'TKT987654321',
  bookingNumber: 'BK123456789',
} as BookingCompletedEmailProps;

export default BookingCompletedEmail;
