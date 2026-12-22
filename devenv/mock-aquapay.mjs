// A stand-in for the AQUA Pay payments API, for local tests only. It answers the calls the
// plugin makes, in the shape AQUA Pay answers them, and has /_mock/ routes to move a payment
// along (accept before confirmation, pay, revoke, expire). No dependencies.
import http from 'node:http';
import { randomBytes } from 'node:crypto';

const KEY = process.env.MOCK_KEY ?? 'ak_live_testkey000000000000';
const TTL_MS = Number(process.env.MOCK_TTL_S ?? 600) * 1000;
const PORT = Number(process.env.MOCK_PORT ?? 8787);
const USDT_ASSET = 'ce091c998b83c78bb71a632313ba3760f1763d9cfcffae02258ffa9865a37bd2';
const ALLOWANCE = 0.01; // the Liquid fee AQUA Pay lets the merchant cover

const payments = new Map();
const idem = new Map();
const log = [];

function view(p) {
    if (p.status === 'pending' && Date.now() > p.expiresAt && p.acceptance !== 'accepted') p.status = 'expired';
    const usdt = p.status === 'pending' || p.status === 'paid' || p.late;
    return {
        payment_id: p.id, status: p.status, amount_fiat: p.amount, currency: p.currency,
        amount_sats: 12345, invoice_sats: 12345,
        methods: ['lightning', 'liquid', 'usdt'],
        lightning_invoice: 'lnbc1mock', liquid_address: p.address,
        usdt_amount: p.usdtAmount,
        usdt_bip21_uri: `liquidnetwork:${p.address}?amount=${p.usdtAmount}&assetid=${USDT_ASSET}`,
        checkout_url: `https://pay.example/pay/${p.id}`,
        expires_at: new Date(p.expiresAt).toISOString(),
        created_at: new Date(p.createdAt).toISOString(),
        settled_at: p.status === 'paid' ? new Date().toISOString() : null,
        settled_asset: p.status === 'paid' ? 'usdt' : null,
        acceptance: p.acceptance, accepted_txid: p.txid, accepted_asset: p.txid ? 'usdt' : null,
        reference: p.reference, metadata: p.metadata,
    };
}

function send(res, status, body) {
    res.writeHead(status, { 'content-type': 'application/json' });
    res.end(JSON.stringify(body));
}

const server = http.createServer((req, res) => {
    let raw = '';
    req.on('data', c => raw += c);
    req.on('end', () => {
        const url = new URL(req.url, 'http://x');
        const entry = { t: new Date().toISOString(), method: req.method, path: url.pathname + url.search,
            idem: req.headers['idempotency-key'] ?? null, body: raw ? JSON.parse(raw) : null };
        log.push(entry);
        console.log(JSON.stringify(entry));

        // Test controls (not part of AQUA Pay)
        let m = url.pathname.match(/^\/_mock\/(\w+)\/(accept|pay|revoke|expire)$/);
        if (m && req.method === 'POST') {
            const p = payments.get(m[1]);
            if (!p) return send(res, 404, { error: 'no such payment' });
            if (m[2] === 'accept') { p.acceptance = 'accepted'; p.txid = randomBytes(32).toString('hex'); }
            if (m[2] === 'pay') { if (p.status === 'expired') p.late = true; p.status = 'paid'; p.txid ??= randomBytes(32).toString('hex'); }
            if (m[2] === 'revoke') { p.acceptance = 'revoked'; }
            if (m[2] === 'expire') { p.expiresAt = Date.now() - 1; }
            return send(res, 200, view(p));
        }
        if (url.pathname === '/_mock/log') return send(res, 200, log);
        if (url.pathname === '/_mock/payments') return send(res, 200, [...payments.values()].map(view));

        if (req.headers.authorization !== `Bearer ${KEY}`) return send(res, 401, { error: 'invalid_api_key' });

        if (req.method === 'GET' && url.pathname === '/api/v1/payments/list') {
            return send(res, 200, { payments: [...payments.values()].slice(0, Number(url.searchParams.get('limit') ?? 50)).map(view) });
        }
        if (req.method === 'POST' && url.pathname === '/api/v1/payments') {
            const body = entry.body ?? {};
            const key = req.headers['idempotency-key'];
            if (key && idem.has(key)) {
                const prev = idem.get(key);
                if (prev.hash !== raw) return send(res, 422, { error: 'idempotency_key_reused_with_different_payload' });
                return send(res, 201, view(payments.get(prev.id)));
            }
            const amount = Number(body.amount);
            if (!(amount > 0) || !body.currency) return send(res, 400, { error: 'amount and currency are required' });
            if (body.currency !== 'USD') return send(res, 400, { error: 'mock only prices USD' });
            const id = 'pay_' + randomBytes(8).toString('hex');
            const p = {
                id, amount, currency: body.currency, reference: body.reference ?? null, metadata: body.metadata ?? null,
                address: 'lq1qq' + randomBytes(20).toString('hex'),
                usdtAmount: Math.max(0.01, amount - ALLOWANCE).toFixed(2),
                status: 'pending', acceptance: 'none', txid: null,
                createdAt: Date.now(), expiresAt: Date.now() + TTL_MS,
            };
            payments.set(id, p);
            if (key) idem.set(key, { hash: raw, id });
            return send(res, 201, view(p));
        }
        m = url.pathname.match(/^\/api\/v1\/payments\/(\w+)$/);
        if (req.method === 'GET' && m) {
            const p = payments.get(m[1]);
            return p ? send(res, 200, view(p)) : send(res, 404, { error: 'Payment not found' });
        }
        send(res, 404, { error: 'not found' });
    });
});
server.listen(PORT, '0.0.0.0', () => console.log(`mock AQUA Pay on :${PORT}`));
