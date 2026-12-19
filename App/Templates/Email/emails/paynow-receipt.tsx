import { Heading, Hr, Text } from '@react-email/components';
import { EmailLayout } from './lib/layout';
import { TextCallToAction } from './lib/call-to-action';

interface PayNowReceiptEmailProps {
  baseUrl: string;
  brandName: string;
  logoUrl: string;
  tagline: string;
  userName: string;
  userEmail: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  orderId: string;
  paidDate: string;
  total: string;
  lineCount: string;
  payeePhone: string;
}

const body = {
  fontSize: '18px',
  color: '#111827',
  lineHeight: '1.75',
  margin: '0 0 24px 0',
  fontWeight: '500',
} as const;

const line = {
  fontSize: '16px',
  color: '#111827',
  lineHeight: '1.5',
  margin: '0 0 12px 0',
} as const;

const small = {
  fontSize: '14px',
  color: '#4b5563',
  lineHeight: '1.5',
  margin: '0 0 16px 0',
} as const;

// Handlebars renders this at send time: {{#each lines}} repeats once per booking of the order
export const PayNowReceiptEmail = ({
  baseUrl = '{{ baseUrl }}',
  brandName = '{{ brandName }}',
  logoUrl = '{{ logoUrl }}',
  tagline = '{{ tagline }}',
  whatsappUrl = '{{ whatsappUrl }}',
  telegramUrl = '{{ telegramUrl }}',
  supportEmail = '{{ supportEmail }}',
  userName = '{{ userName }}',
  userEmail = '{{ userEmail }}',
  orderId = '{{ orderId }}',
  paidDate = '{{ paidDate }}',
  total = '{{ total }}',
  lineCount = '{{ lineCount }}',
  payeePhone = '{{ payeePhone }}',
}: PayNowReceiptEmailProps) => {
  const subject = `${brandName} - PayNow receipt`;
  const previewText = `Hi ${userName}, we received S$${total} by PayNow for ${lineCount} booking(s).`;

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
        Payment received, {userName}
      </Heading>

      <Text style={body}>
        We received <strong>S${total}</strong> by PayNow on {paidDate}. We are now trying to get your ticket(s):
      </Text>

      {'{{#each lines}}'}
      <Text style={line}>
        <strong>{'{{ this.direction }}'}</strong>
        <br />
        {'{{ this.date }}'}, {'{{ this.time }}'} · {'{{ this.passenger }}'}
        <br />
        S${'{{ this.amount }}'}
        {'{{#if this.priority}}'} (incl. priority S${'{{ this.priorityFee }}'}){'{{/if}}'}
      </Text>
      {'{{/each}}'}

      <Hr />

      <Text style={line}>
        <strong>Total paid: S${total}</strong>
      </Text>

      <Text style={small}>
        If we cannot get a ticket, we send the money back by PayNow to {payeePhone}. Receipt number: {orderId}.
      </Text>

      <TextCallToAction href={`${baseUrl}/bookings`} text="See your bookings" />
    </EmailLayout>
  );
};

// Preview props for development
PayNowReceiptEmail.PreviewProps = {
  baseUrl: 'https://snatcherseal.example',
  brandName: 'SnatcherSeal',
  logoUrl: 'https://snatcherseal.example/logo.png',
  tagline: 'Never miss a KTMB train ticket',
  telegramUrl: 'https://t.me/snatcherseal',
  whatsappUrl: 'https://wa.me/60123456789',
  supportEmail: 'support@snatcherseal.example',
  userName: 'John Doe',
  userEmail: 'john@example.com',
  orderId: '3f2c0b9e-0c4b-4b8e-9c55-2b1f0f5e8a11',
  paidDate: 'Sat, Dec 19 2026 14:30',
  total: '36.00',
  lineCount: '2',
  payeePhone: '+65 ****4567',
} as PayNowReceiptEmailProps;

export default PayNowReceiptEmail;
