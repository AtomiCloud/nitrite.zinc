// Main email templates
export { default as BookingCompletedEmail } from './booking-completed';
export { default as BookingCancelledEmail } from './booking-cancelled';
export { default as BookingTerminatedEmail } from './booking-terminated';
export { default as BookingRefundedEmail } from './booking-refunded';
export { default as BookingDuplicateEmail } from './booking-duplicate';
export { default as BookingManualInterventionEmail } from './booking-manual-intervention';
export { default as FeeAnnouncementEmail } from './fee-announcement';
export { default as CardDeclinedEmail } from './card-declined';
export { default as CardRefundSentEmail } from './card-refund-sent';
export { default as PayNowReceiptEmail } from './paynow-receipt';
export { default as PayNowRefundSentEmail } from './paynow-refund-sent';

// Component library
export * from './lib/header';
export * from './lib/footer';
export * from './lib/booking-details';
export * from './lib/trust-banner';
export * from './lib/call-to-action';
export * from './lib/layout';
