import test from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const vault = createRequire(import.meta.url)('../account-vault.js');

const proto = (email) => Buffer.from(`\n\x1cuserStatusSentinelKey\x12${email}\x1a\x05Pro`).toString('base64');

test('stripForeignIdentityItems drops identity items embedding another account email', () => {
  const items = {
    antigravityAuthStatus: JSON.stringify({ email: 'user-a@example.com', name: 'UserA', apiKey: 'k' }),
    'antigravityUnifiedStateSync.userStatus': Buffer.from(proto('user-b@example.com')).toString('base64'),
    'antigravityUnifiedStateSync.modelCredits': Buffer.from('credits-no-email').toString('base64'),
  };
  const forA = vault.stripForeignIdentityItems(items, 'user-a@example.com');
  assert.ok(forA.antigravityAuthStatus);
  assert.equal(forA['antigravityUnifiedStateSync.userStatus'], undefined);
  assert.ok(forA['antigravityUnifiedStateSync.modelCredits']);

  const forB = vault.stripForeignIdentityItems(items, 'user-b@example.com');
  assert.equal(forB.antigravityAuthStatus, undefined);
  assert.ok(forB['antigravityUnifiedStateSync.userStatus']);
});
