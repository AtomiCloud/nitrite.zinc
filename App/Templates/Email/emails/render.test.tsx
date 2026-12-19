import { describe, expect, test } from 'bun:test';
import Handlebars from 'handlebars';
import { render } from '@react-email/components';
import type { ComponentType } from 'react';
import * as emails from './index';

// What zinc does at send time, minus .NET: render the template to HTML, then fill the
// Handlebars markers (strict: any variable zinc does not supply throws).
// `bun test` runs in CI (scripts/ci/test.sh unit).

const templates: Record<string, ComponentType> = {
  'booking-completed': emails.BookingCompletedEmail,
  'booking-cancelled': emails.BookingCancelledEmail,
  'booking-terminated': emails.BookingTerminatedEmail,
  'booking-refunded': emails.BookingRefundedEmail,
  'booking-duplicate': emails.BookingDuplicateEmail,
  'booking-manual-intervention': emails.BookingManualInterventionEmail,
  'fee-announcement': emails.FeeAnnouncementEmail,
  'card-declined': emails.CardDeclinedEmail,
  'card-refund-sent': emails.CardRefundSentEmail,
  'paynow-receipt': emails.PayNowReceiptEmail,
  'paynow-refund-sent': emails.PayNowRefundSentEmail,
};

import { placeholders, real } from './fixtures';

const fill = async (Template: ComponentType, ctx: object) =>
  Handlebars.compile((await render(<Template />)).replaceAll('<!-- -->', ''), { strict: true })(ctx);

describe.each(Object.entries(templates))('%s', (_name, Template) => {
  test('fills every marker and shows the real contacts', async () => {
    const html = await fill(Template, real);
    expect(html).not.toContain('{{');
    expect(html).toContain('https://wa.me/6591234567');
    expect(html).toContain('help@snatcherseal.com');
    expect(html).toContain('https://staging.snatcherseal.com/brand/email/logo-128.png');
  });

  test('never emails a placeholder contact', async () => {
    const html = await fill(Template, placeholders);
    expect(html).not.toContain('{{');
    expect(html).not.toContain('.example');
    expect(html).not.toContain('0000000000');
    expect(html).toContain('Visit SnatcherSeal');
  });

  test('is email-safe: tables, inline colours, dark-mode hooks, sized images', async () => {
    const html = await fill(Template, real);
    expect(html).toContain('name="color-scheme" content="light dark"');
    expect(html).toContain('prefers-color-scheme: dark');
    expect(html).not.toMatch(/display:\s*(flex|grid)/);
    expect(html).not.toContain('linear-gradient');
    expect(html).not.toContain('<Tailwind');
    for (const img of html.match(/<img[^>]*>/g) ?? []) {
      expect(img).toMatch(/alt="[^"]+"/);
      expect(img).toMatch(/width="\d+"/);
      expect(img).toMatch(/height="\d+"/);
      expect(img).toMatch(/src="https:\/\//);
    }
    // Gmail clips messages above ~102 KB
    expect(html.length).toBeLessThan(90_000);
  });

  test('keeps the seal palette and fonts, drops the old teal look', async () => {
    const html = await fill(Template, real);
    expect(html).toContain('#f26b5b'); // coral
    expect(html).toContain('#15295a'); // navy
    expect(html).toContain('Bricolage Grotesque');
    expect(html).toContain('Figtree');
    expect(html).not.toContain('#0f766e'); // old teal
    expect(html).not.toContain('Inter,');
  });
});

describe('conditional copy', () => {
  test('card-declined drops the reactivate button when the card is out of revivals', async () => {
    const html = await fill(emails.CardDeclinedEmail, { ...real, hasReactivate: false });
    expect(html).not.toContain('I have updated my card');
    expect(html).toContain('Manage your card');
  });

  test('terminated shows the card refund line or the wallet line, never both', async () => {
    const card = await fill(emails.BookingTerminatedEmail, { ...real, isCard: true });
    const wallet = await fill(emails.BookingTerminatedEmail, { ...real, isCard: false });
    expect(card).toContain('will go to your card');
    expect(card).not.toContain('Partial Refund (Per Policy)');
    expect(wallet).toContain('Partial Refund (Per Policy)');
    expect(wallet).not.toContain('will go to your card');
  });

  test('duplicate / review point at the site, not a fake mailbox, until a support email is set', async () => {
    for (const T of [emails.BookingDuplicateEmail, emails.BookingManualInterventionEmail]) {
      expect(await fill(T, placeholders)).toContain('contact us at https://staging.snatcherseal.com');
      expect(await fill(T, real)).toContain('contact us at help@snatcherseal.com');
    }
  });
});
