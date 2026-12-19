import type { ReactNode } from 'react';
import { color, font, tones, type Tone } from './theme';
import { Badge, H3, Panel } from './ui';

interface BookingDetailsProps {
  bookingId: string;
  status: 'Confirmed' | 'Cancelled' | 'Terminated' | 'Refunded' | 'Duplicate' | 'Under Review';
  direction: string;
  bookingDate: string;
  bookingTime: string;
  ticketNumber?: string;
  bookingNumber?: string;
  cancellationDate?: string;
  terminationDate?: string;
  refundDate?: string;
}

// The details card: cream-on-navy-soft panel with label / value rows (a real table, one
// row per field, so it never relies on flex or grid).
export const BookingDetails = ({
  bookingId,
  status,
  direction,
  bookingDate,
  bookingTime,
  ticketNumber,
  bookingNumber,
  cancellationDate,
  terminationDate,
  refundDate,
}: BookingDetailsProps) => {
  return (
    <table role="presentation" width="100%" cellPadding={0} cellSpacing={0} style={{ margin: '8px 0 28px 0' }}>
      <tbody>
        <tr>
          <td
            bgcolor="#fbf5ec"
            className="dm-page dm-line dm-ink"
            style={{
              backgroundColor: color.paper,
              color: color.ink,
              border: `1px solid ${color.lineStrong}`,
              borderRadius: '16px',
              padding: '24px',
            }}
          >
            <H3>📋 {getHeadingTitle(status)} Details</H3>

            <DetailItem label="Booking ID" value={bookingId} isStrong />
            <DetailItem label="Status" value={<StatusBadge status={status} />} />
            <DetailItem label="Direction" value={direction} />
            <DetailItem label={getDateLabel(status)} value={bookingDate} />
            <DetailItem label={getTimeLabel(status)} value={bookingTime} />

            {ticketNumber && <DetailItem label="Ticket Number" value={ticketNumber} isStrong />}
            {bookingNumber && <DetailItem label="Booking Reference" value={bookingNumber} isStrong />}
            {cancellationDate && <DetailItem label="Cancellation Date" value={cancellationDate} />}
            {terminationDate && <DetailItem label="Termination Date" value={terminationDate} />}
            {refundDate && <DetailItem label="Refund Date" value={refundDate} />}
          </td>
        </tr>
      </tbody>
    </table>
  );
};

interface RefundInfoProps {
  refundType: 'Full Refund' | 'Partial Refund (Per Policy)';
  refundStatus: 'Instant' | 'Processing';
  refundMethod: string;
  withdrawalAvailable: boolean;
  variant?: 'green' | 'blue' | 'yellow';
}

const refundTone: Record<NonNullable<RefundInfoProps['variant']>, Tone> = {
  green: 'success',
  blue: 'sky',
  yellow: 'warning',
};

export const RefundInfo = ({
  refundType,
  refundStatus,
  refundMethod,
  withdrawalAvailable,
  variant = 'green',
}: RefundInfoProps) => {
  const tone = refundTone[variant] ?? 'success';
  return (
    <Panel tone={tone} title="💰 Refund Information">
      <DetailItem label="Refund Type" value={refundType} tone={tone} />
      <DetailItem
        label="Refund Status"
        value={
          <Badge tone={tone} onPanel>
            {refundStatus}
          </Badge>
        }
        tone={tone}
      />
      <DetailItem label="Refund Method" value={refundMethod} tone={tone} />
      <DetailItem label="Withdrawal Available" value={withdrawalAvailable ? 'Yes - Anytime' : 'No'} tone={tone} />
    </Panel>
  );
};

interface DetailItemProps {
  label: string;
  value: ReactNode;
  isStrong?: boolean;
  tone?: Tone;
}

// Label above value on phones (the .stack classes), side by side on wide screens.
const DetailItem = ({ label, value, isStrong, tone }: DetailItemProps) => {
  const ink = tone ? tones[tone].ink : color.ink;
  const soft = tone ? tones[tone].ink : color.inkSoft;
  const line = tone ? tones[tone].line : color.line;
  const inkCls = tone ? `dm-fg-${tone}` : 'dm-ink';
  const softCls = tone ? `dm-fg-${tone}` : 'dm-soft';
  const lineCls = tone ? `dm-bd-${tone}` : 'dm-rule';
  return (
    <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
      <tbody>
        <tr>
          <td
            className={`stack stack-label ${softCls} ${lineCls}`}
            width="38%"
            valign="top"
            style={{
              padding: '11px 0 2px 0',
              borderTop: `1px solid ${line}`,
              color: soft,
              fontFamily: font.body,
              fontSize: '12px',
              lineHeight: '20px',
              fontWeight: 700,
              textTransform: 'uppercase',
              letterSpacing: '0.6px',
            }}
          >
            {label}
          </td>
          <td
            className={`stack ${inkCls} ${lineCls}`}
            valign="top"
            style={{
              padding: '9px 0 9px 12px',
              borderTop: `1px solid ${line}`,
              color: ink,
              fontFamily: font.body,
              fontSize: '15px',
              lineHeight: '22px',
              fontWeight: isStrong ? 800 : 600,
            }}
          >
            {value}
          </td>
        </tr>
      </tbody>
    </table>
  );
};

const statusTone: Record<string, Tone> = {
  Confirmed: 'success',
  Cancelled: 'danger',
  Terminated: 'warning',
  Refunded: 'sky',
  Duplicate: 'sky',
  'Under Review': 'warning',
};

const StatusBadge = ({ status }: { status: string }) => <Badge tone={statusTone[status] ?? 'info'}>{status}</Badge>;

const getHeadingTitle = (status: string) => {
  switch (status) {
    case 'Confirmed':
      return 'Booking Confirmation';
    case 'Cancelled':
      return 'Cancelled Booking';
    case 'Terminated':
      return 'Terminated Booking';
    case 'Refunded':
      return 'Refunded Booking';
    case 'Duplicate':
      return 'Duplicate Booking';
    case 'Under Review':
      return 'Booking Under Review';
    default:
      return 'Booking';
  }
};

const getDateLabel = (status: string) => {
  // 'Under Review' is a still-live booking (nothing rescheduled/cancelled), so
  // show the plain travel date rather than the "Original …" wording that the
  // terminal states use.
  return status === 'Confirmed' || status === 'Under Review' ? 'Travel Date' : 'Original Date';
};

const getTimeLabel = (status: string) => {
  return status === 'Confirmed' || status === 'Under Review' ? 'Departure Time' : 'Original Time';
};
