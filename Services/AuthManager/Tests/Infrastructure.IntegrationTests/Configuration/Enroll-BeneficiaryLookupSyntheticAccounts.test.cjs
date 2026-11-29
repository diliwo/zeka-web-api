const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { EventEmitter } = require('node:events');
const fs = require('node:fs');
const http = require('node:http');
const https = require('node:https');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { test } = require('node:test');

const fixtureInput = 'ZEKA_MVP02_ENROLLMENT_TEST_INPUT';
const gatewayOrigin = 'https://app.mvp02.zeka-m1.test:24446';
const mailpitOrigin = 'http://127.0.0.1:18025';
const sessionPath = '/api/v1/browser-session';
const registrationPath = sessionPath + '/onboarding/registrations';
const roles = ['ownerA', 'ownerB', 'assigned'];
const fixtureId = 'c024afec';
const project = 'zeka-mvp02-' + fixtureId;

function installFixtureTransport({ scenario, canary, subjects, organisations, memberships }) {
  const verified = new Set();
  const registered = new Map();
  const antiforgery = 'csrf-' + canary;
  const accessToken = [canary, canary, canary].join('.');
  const verification = canary.repeat(3);
  const appCookie = '__Secure-ZekaCsrf=' + canary;
  const enrolmentCookie = '__Secure-ZekaOnboarding=' + canary;
  let mailPolls = 0;

  function send(url, options, bytes) {
    assert.equal(options.agent, false);
    assert.equal(options.timeout, 8000);
    assert.equal(options.method, bytes ? 'POST' : 'GET');
    const headers = options.headers;
    const payload = bytes ? JSON.parse(bytes.toString('utf8')) : undefined;
    if (bytes) {
      assert.equal(headers['Content-Type'], 'application/json');
      assert.equal(headers['Content-Length'], bytes.length);
    }

    if (url.origin === mailpitOrigin) {
      assert.deepEqual(headers, {});
      assert.equal(options.ca, undefined);
      if (url.pathname === '/api/v1/search') {
        const email = url.searchParams.get('query').slice(3);
        assert.equal(url.searchParams.get('query'), 'to:' + email);
        if (email === 'mvp02-admission-probe@example.invalid') {
          assert.equal(url.searchParams.get('limit'), '1');
          return { body: { messages: scenario === 'bad-mailpit-preflight' ? null : [] } };
        }
        assert.equal(url.searchParams.get('limit'), '5');
        assert.ok(registered.has(email));
        const relevant = { ID: scenario === 'bad-message-id' ? '../unsafe' : email.split('@')[0], To: [{ Address: email }] };
        const ignored = { ID: 'other', To: [{ Address: 'unrelated@example.invalid' }] };
        const messages = scenario === 'ambiguous-message' ? [relevant, relevant] : [ignored, relevant];
        if (scenario === 'poll' && mailPolls++ === 0) return { body: { messages: [ignored] } };
        return { body: { messages } };
      }
      assert.ok(url.pathname.startsWith('/api/v1/message/'));
      const email = url.pathname.slice('/api/v1/message/'.length) + '@example.invalid';
      assert.ok(registered.has(email));
      const link = new URL('/verify-email', gatewayOrigin);
      link.hash = 'token=' + verification;
      if (scenario === 'bad-verification-token') link.hash += '&extra=unexpected';
      if (scenario === 'wrong-verification-origin') link.hostname = 'example.invalid';
      const text = 'https://example.invalid/unrelated-link\n' + link.href;
      return { body: { Text: scenario === 'missing-message-text' ? null : text } };
    }

    assert.equal(url.origin, gatewayOrigin);
    assert.equal(options.rejectUnauthorized, true);
    assert.equal(options.family, 4);
    assert.deepEqual(options.ca, Buffer.from('synthetic CA fixture\n'));
    options.lookup('unused.invalid', {}, (error, ip, family) => {
      assert.equal(error, null);
      assert.equal(ip, '127.0.0.1');
      assert.equal(family, 4);
    });
    assert.equal(headers.Origin, gatewayOrigin);
    assert.equal(headers.Accept, 'application/json');
    if (!url.pathname.startsWith(registrationPath)) assert.ok(!headers.Cookie?.includes(enrolmentCookie));
    assert.ok(!headers.Cookie?.includes('unrelated='));
    if (url.pathname === sessionPath + '/csrf') {
      if (scenario === 'provider-unavailable') return { status: 503, body: { diagnostic: canary } };
      if (scenario === 'body-limit') return { raw: Buffer.alloc(262145) };
      if (scenario === 'timeout') return { timeout: true };
      if (scenario === 'connection-error') {
        const error = new Error(canary);
        error.code = 'ECONNRESET';
        throw error;
      }
      if (headers.Authorization) assert.equal(headers.Authorization, 'Bearer ' + accessToken);
      return {
        cookies: [appCookie + '; Secure; HttpOnly', 'unrelated=' + canary],
        body: { contractVersion: 1, csrfToken: scenario === 'bad-csrf' ? '' : antiforgery },
      };
    }
    assert.equal(headers['X-Zeka-CSRF'], antiforgery);
    assert.ok(headers.Cookie?.includes(appCookie));
    if (url.pathname === registrationPath) {
      const role = payload.lastName;
      assert.ok(roles.includes(role));
      assert.equal(payload.firstName, 'Fixture');
      assert.match(payload.email, new RegExp('^mvp02-' + fixtureId + '-' + role.toLowerCase() + '-[a-f0-9]{12}@example\\.invalid$'));
      assert.ok(payload.password.length >= 32);
      assert.ok(!registered.has(payload.email));
      assert.ok(!(scenario === 'resume' && role === 'ownerA'));
      registered.set(payload.email, payload);
      return { status: 202, cookies: [enrolmentCookie + '; Secure; HttpOnly'] };
    }
    if (url.pathname === registrationPath + '/email-verification/exchange') {
      assert.ok(headers.Cookie?.includes(enrolmentCookie));
      assert.deepEqual(payload, { token: verification });
      verified.add([...registered.keys()].at(-1));
      return { status: 204 };
    }
    if (url.pathname === sessionPath + '/sign-in') {
      const role = roles.find(candidate => payload.email.startsWith('mvp02-' + fixtureId + '-' + candidate.toLowerCase() + '-'));
      assert.ok(role);
      if (!(scenario === 'resume' && role === 'ownerA')) {
        assert.ok(verified.has(payload.email));
        assert.equal(payload.password, registered.get(payload.email).password);
      }
      return {
        body: {
          contractVersion: 1,
          subjectId: subjects[role],
          accessToken: scenario === 'bad-session' ? canary : accessToken,
        },
      };
    }

    assert.equal(url.pathname, sessionPath + '/organisations');
    assert.equal(headers.Authorization, 'Bearer ' + accessToken);
    assert.match(headers['Idempotency-Key'], /^[a-f0-9-]{36}$/);
    const role = payload.displayName === 'MVP02 Fixture Alpha' ? 'ownerA' : 'ownerB';
    assert.equal(payload.displayName, role === 'ownerA' ? 'MVP02 Fixture Alpha' : 'MVP02 Fixture Beta');
    return {
      status: 201,
      body: {
        contractVersion: 1,
        subjectId: scenario === 'wrong-owner' ? subjects.assigned : subjects[role],
        organisationId: scenario === 'duplicate-organisation' ? organisations.ownerA : organisations[role],
        membershipId: memberships[role],
      },
    };
  }

  function request(url, options, onResponse) {
    const pending = new EventEmitter();
    pending.destroy = error => pending.emit('error', error);
    pending.end = bytes => queueMicrotask(() => {
      let fixture;
      try {
        fixture = send(url, options, bytes);
      } catch (error) {
        pending.emit('error', error);
        return;
      }
      if (fixture.timeout) {
        pending.emit('timeout');
        return;
      }
      const response = new EventEmitter();
      let destroyed = false;
      response.destroy = error => {
        destroyed = true;
        response.emit('error', error);
      };
      response.statusCode = fixture.status ?? 200;
      response.headers = { 'set-cookie': fixture.cookies };
      onResponse(response);
      response.emit('data', fixture.raw ?? Buffer.from(JSON.stringify(fixture.body ?? {})));
      if (!destroyed) response.emit('end');
    });
    return pending;
  }

  https.request = (url, ...args) => {
    assert.equal(url.protocol, 'https:');
    return request(url, ...args);
  };
  http.request = (url, ...args) => {
    assert.equal(url.protocol, 'http:');
    return request(url, ...args);
  };
}

function execute(t, scenario, flags = []) {
  const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'zeka-beneficiary-lookup-enrollment-'));
  const root = path.join(scratch, project);
  const tls = path.join(root, 'tls');
  fs.mkdirSync(root);
  fs.mkdirSync(tls);
  const ca = path.join(tls, 'ca.pem');
  const accounts = path.join(root, 'synthetic-accounts.json');
  const bindings = path.join(root, 'synthetic-auth-bindings.json');
  fs.writeFileSync(ca, 'synthetic CA fixture\n');
  t.after(() => {
    for (const file of [ca, accounts, bindings]) {
      if (fs.existsSync(file)) fs.unlinkSync(file);
    }
    for (const folder of [tls, root, scratch]) fs.rmdirSync(folder);
  });

  const canary = randomUUID().replaceAll('-', '');
  const makeIds = () => Object.fromEntries(roles.map(role => [role, randomUUID()]));
  const subjects = makeIds();
  const organisations = makeIds();
  const memberships = makeIds();
  let previous;
  if (['resume', 'invalid-resume'].includes(scenario)) {
    previous = JSON.stringify(roles.map((role, index) => ({
      role,
      email: 'mvp02-' + fixtureId + '-' + role.toLowerCase() + '-' + canary.slice(0, 12) + '@example.invalid',
      password: canary + randomUUID(),
      ...(index < 2 && {
        organisationName: 'MVP02 Fixture ' + (index === 0 ? 'Alpha' : 'Beta'),
        idempotencyKey: scenario === 'invalid-resume' ? 'invalid' : randomUUID(),
      }),
    })));
    fs.writeFileSync(accounts, previous);
  }
  const source = path.resolve(__dirname, '../../../../../Deployments/local-stack/beneficiary-lookup/Enroll-BeneficiaryLookupSyntheticAccounts.cjs');
  const result = spawnSync(process.execPath, ['--require', __filename, source, root, ...flags], {
    cwd: scratch,
    env: {
      NODE_V8_COVERAGE: process.env.NODE_V8_COVERAGE,
      SystemRoot: process.env.SystemRoot,
      [fixtureInput]: JSON.stringify({ scenario, canary, subjects, organisations, memberships }),
    },
    encoding: 'utf8',
    timeout: 8000,
    windowsHide: true,
  });
  assert.ifError(result.error);
  assert.equal(result.signal, null);
  assert.ok(!result.stdout.includes(canary) && !result.stderr.includes(canary), 'Fixture data must stay out of console output');
  return { result, accounts, bindings, previous, subjects, organisations, memberships };
}

if (process.env[fixtureInput]) {
  // Preloaded only by the subprocesses above. All network I/O stops at the request seam.
  installFixtureTransport(JSON.parse(process.env[fixtureInput]));
} else {
  for (const scenario of ['poll', 'resume']) {
    test('enrols three distinct synthetic users and binds only the two owners (' + scenario + ')', t => {
      const flags = scenario === 'resume' ? ['--resume-after-owner-a-verification'] : [];
      const { result, accounts, bindings, previous, subjects, organisations, memberships } = execute(t, scenario, flags);
      assert.equal(result.status, 0, result.stderr);
      assert.equal(result.stderr, '');
      assert.equal(result.stdout, roles.map(role => role + ' enrollment passed\n').join('') + 'AUTH_BINDINGS_READY\n');
      const accountData = fs.readFileSync(accounts, 'utf8');
      if (previous) assert.equal(accountData, previous, 'Resume keeps the original account file');
      else assert.deepEqual(JSON.parse(accountData).map(account => account.role), roles);
      assert.deepEqual(JSON.parse(fs.readFileSync(bindings, 'utf8')), {
        project,
        ownerA: { subjectId: subjects.ownerA, organisationId: organisations.ownerA, membershipId: memberships.ownerA, name: 'MVP02 Fixture Alpha' },
        ownerB: { subjectId: subjects.ownerB, organisationId: organisations.ownerB, membershipId: memberships.ownerB, name: 'MVP02 Fixture Beta' },
        assigned: { subjectId: subjects.assigned },
      });
    });
  }

  const negatives = [
    ['provider-unavailable', 'gateway-auth-preflight (Unexpected response 503, expected 200)', false],
    ['bad-csrf', 'gateway-auth-preflight', false],
    ['timeout', 'gateway-auth-preflight', false],
    ['body-limit', 'gateway-auth-preflight', false],
    ['connection-error', 'gateway-auth-preflight (ECONNRESET)', false],
    ['bad-mailpit-preflight', 'mailpit-preflight', false],
    ['ambiguous-message', 'ownerA/mail-verification', true],
    ['bad-message-id', 'ownerA/mail-verification', true],
    ['wrong-verification-origin', 'ownerA/mail-verification', true],
    ['missing-message-text', 'ownerA/mail-verification', true],
    ['bad-verification-token', 'ownerA/mail-verification', true],
    ['bad-session', 'ownerA/sign-in', true],
    ['wrong-owner', 'ownerA/organisation-creation', true],
    ['duplicate-organisation', 'assigned/sign-in', true],
    ['invalid-resume', 'mailpit-preflight', true, ['--resume-after-owner-a-verification']],
    ['unknown-action', 'initialize', false, ['--unknown']],
  ];
  for (const [scenario, stage, expectAccounts, flags] of negatives) {
    test('refuses ' + scenario + ' without exporting a binding or raw provider diagnostics', t => {
      const { result, accounts, bindings } = execute(t, scenario, flags);
      assert.equal(result.status, 1);
      assert.equal(result.stderr, 'MVP02 synthetic enrollment stopped at ' + stage + '\n');
      assert.ok(!result.stdout.includes('AUTH_BINDINGS_READY'));
      assert.equal(fs.existsSync(bindings), false);
      assert.equal(fs.existsSync(accounts), expectAccounts);
    });
  }
}
