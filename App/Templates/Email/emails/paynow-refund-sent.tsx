import { H1, P } from './lib/ui';
import { EmailLayout } from './lib/layout';
import { TextCallToAction } from './lib/call-to-action';

interface PayNowRefundSentEmailProps {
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
  reason: string;
  refundAmount: string;
  payeePhone: string;
  refundDate: string;
}

export const PayNowRefundSentEmail = ({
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
  reason = '{{ reason }}',
  refundAmount = '{{ refundAmount }}',
  payeePhone = '{{ payeePhone }}',
  refundDate = '{{ refundDate }}',
}: PayNowRefundSentEmailProps) => {
  const subject = `${brandName} - Your PayNow refund was sent`;
  const previewText = `Hi ${userName}, we sent S$${refundAmount} back to your PayNow ${payeePhone}.`;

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
      <H1>Refund sent, {userName}</H1>

      <P>
        {reason} We sent <strong>S${refundAmount}</strong> back to your PayNow{' '}
        <span style={{ whiteSpace: 'nowrap' }}>{payeePhone}</span> on {refundDate}.
      </P>

      <P>
        Booking: {bookingTime} {direction} train on {bookingDate}. Booking ID: {bookingId}.
      </P>

      <TextCallToAction href={`${baseUrl}/bookings`} text="See your bookings" />
    </EmailLayout>
  );
};

PayNowRefundSentEmail.PreviewProps = {
  baseUrl: 'https://snatcherseal.example',
  brandName: 'SnatcherSeal',
  logoUrl: 'https://snatcherseal.example/logo.png',
  tagline: 'Never miss a KTMB train ticket',
  telegramUrl: 'https://t.me/snatcherseal',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@snatcherseal.example',
  userName: 'John Doe',
  userEmail: 'john@example.com',
  bookingId: 'BB123456789',
  direction: 'Singapore → Johor Bahru',
  bookingDate: 'Sat, Dec 26 2026',
  bookingTime: '08:30',
  reason: 'We could not get your ticket before the cut-off.',
  refundAmount: '18.00',
  payeePhone: '+659*****67',
  refundDate: 'Sat, Dec 19 2026',
} as PayNowRefundSentEmailProps;

export default PayNowRefundSentEmail;
