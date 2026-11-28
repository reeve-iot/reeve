import { readFileSync } from 'node:fs';
import { X509Certificate } from 'node:crypto';
import { createServer, connect, type Server } from 'node:tls';
import { afterEach, describe, expect, it } from 'vitest';
import { applyTrustedCaCertificates, CaCertificateError, readCaCertificates } from '../src/tls/trustedCaCertificates.js';
import * as tls from 'node:tls';

const ca = readFileSync(new URL('./fixtures/test-ca.pem', import.meta.url), 'utf8');
const cert = readFileSync(new URL('./fixtures/test-server.pem', import.meta.url), 'utf8');
const key = readFileSync(new URL('./fixtures/test-server-key.pem', import.meta.url), 'utf8');
const originals = typeof tls.getCACertificates === 'function' ? tls.getCACertificates('default') : [];

async function openServer(): Promise<{ server: Server; port: number }> {
  const server = createServer({ cert, key }, (socket) => socket.end());
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  const address = server.address();
  if (!address || typeof address === 'string') throw new Error('TLS server did not bind');
  return { server, port: address.port };
}

async function connectTo(port: number): Promise<void> {
  await new Promise<void>((resolve, reject) => {
    const socket = connect({ host: 'localhost', port, rejectUnauthorized: true }, () => {
      socket.end();
      resolve();
    });
    socket.once('error', reject);
  });
}

afterEach(() => {
  if (typeof tls.setDefaultCACertificates === 'function') tls.setDefaultCACertificates(originals);
});

describe('trusted CA certificates', () => {
  it('rebuilds collapsed PEM and validates all certificates', () => {
    expect(readCaCertificates(ca.replace(/\n/g, ''))).toHaveLength(1);
    expect(() => readCaCertificates('not a certificate')).toThrow(CaCertificateError);
  });

  it('refuses server signed by untrusted CA before the call', async () => {
    const { server, port } = await openServer();
    try {
      await expect(connectTo(port)).rejects.toMatchObject({
        code: 'UNABLE_TO_VERIFY_LEAF_SIGNATURE',
      });
    } finally {
      await new Promise<void>((resolve, reject) => server.close((error) => error ? reject(error) : resolve()));
    }
  });

  it.skipIf(typeof tls.getCACertificates !== 'function' || typeof tls.setDefaultCACertificates !== 'function')('allows a server signed by the added CA and retains default roots', async () => {
    const { server, port } = await openServer();
    try {
      applyTrustedCaCertificates(ca);
      await connectTo(port);
      const retained = tls.getCACertificates('default').map((pem) => new X509Certificate(pem).fingerprint256);
      const originalFingerprints = originals.map((pem) => new X509Certificate(pem).fingerprint256);
      for (const originalFp of originalFingerprints) {
        expect(retained).toContain(originalFp);
      }
    } finally {
      await new Promise<void>((resolve, reject) => server.close((error) => error ? reject(error) : resolve()));
    }
  });

  it.skipIf(typeof tls.getCACertificates !== 'function' || typeof tls.setDefaultCACertificates !== 'function')('leaves defaults unchanged for an empty value and rejects invalid input', () => {
    const before = tls.getCACertificates('default');
    applyTrustedCaCertificates('');
    const previous = process.env.REEVE_TRUSTED_CA_CERTIFICATES;
    delete process.env.REEVE_TRUSTED_CA_CERTIFICATES;
    applyTrustedCaCertificates();
    if (previous === undefined) delete process.env.REEVE_TRUSTED_CA_CERTIFICATES;
    else process.env.REEVE_TRUSTED_CA_CERTIFICATES = previous;
    expect(tls.getCACertificates('default')).toEqual(before);
    expect(() => applyTrustedCaCertificates('invalid')).toThrow(CaCertificateError);
  });

  describe('PEM reader validation', () => {
    it('reads a bundle of two certificates as two', () => {
      const bundle = ca + '\n' + ca;
      expect(readCaCertificates(bundle)).toHaveLength(2);
    });

    it('refuses text outside a PEM block', () => {
      const malformed = 'junk\n' + ca + '\nmore junk';
      expect(() => readCaCertificates(malformed)).toThrow(CaCertificateError);
      expect(() => readCaCertificates('plain garbage')).toThrow(
        'REEVE_TRUSTED_CA_CERTIFICATES must contain only PEM certificates'
      );
    });

    it('refuses a non-CERTIFICATE block (e.g. PRIVATE KEY)', () => {
      const key = '-----BEGIN PRIVATE KEY-----\nMIIEvgIBADANBgkqhkiG9w0BAQE\n-----END PRIVATE KEY-----';
      expect(() => readCaCertificates(key)).toThrow(CaCertificateError);
      expect(() => readCaCertificates(key)).toThrow(
        'REEVE_TRUSTED_CA_CERTIFICATES must contain only PEM certificates'
      );
    });

    it('refuses malformed base64 body', () => {
      const malformed = '-----BEGIN CERTIFICATE-----\ninvalid!!!base64\n-----END CERTIFICATE-----';
      expect(() => readCaCertificates(malformed)).toThrow(CaCertificateError);
      expect(() => readCaCertificates(malformed)).toThrow('invalid PEM certificate');
    });

    it('accepts CRLF line endings', () => {
      const withCRLF = ca.replace(/\n/g, '\r\n');
      expect(readCaCertificates(withCRLF)).toHaveLength(1);
    });

    it('accepts literal newline escapes', () => {
      const withEscapedNewlines = ca.replace(/\n/g, '\\n');
      expect(readCaCertificates(withEscapedNewlines)).toHaveLength(1);
    });
  });
});
