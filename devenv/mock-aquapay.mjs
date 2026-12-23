// A stand-in for the AQUA Pay payments API, for local tests only. It answers the calls the
// plugin makes, in the shape AQUA Pay answers them, and has /_mock/ routes to move a payment
// along (accept before confirmation, pay, revoke; detect a Bitcoin transaction) and /_mock/ttl/:s
// to shorten new payments' window. No dependencies.
import http from 'node:http';
import { randomBytes } from 'node:crypto';

const KEY = process.env.MOCK_KEY ?? 'ak_live_testkey000000000000';
let TTL_MS = Number(process.env.MOCK_TTL_S ?? 600) * 1000;
const PORT = Number(process.env.MOCK_PORT ?? 8787);
const USDT_ASSET = 'ce091c998b83c78bb71a632313ba3760f1763d9cfcffae02258ffa9865a37bd2';
const ALLOWANCE = 0.01; // the Liquid fee AQUA Pay lets the merchant cover
const SATS_PER_USD = 1000; // the mock's own price: 1 BTC = 100,000 USD

const payments = new Map();
const idem = new Map();
const log = [];

function view(p, created = false) {
    return {
        payment_id: p.id, status: p.status, amount_fiat: p.amount, currency: p.currency,
        amount_sats: p.sats, invoice_sats: p.sats,
        methods: ['lightning', 'liquid', 'usdt', 'bitcoin'],
        lightning_invoice: p.bolt11, liquid_address: p.address,
        btc_address: p.btcAddress ?? null, btc_amount_sat: p.btcAddress ? p.sats : null,
        btc_bip21_uri: p.btcAddress ? `bitcoin:${p.btcAddress}?amount=${(p.sats / 1e8).toFixed(8)}` : null,
        btc_window_ends_at: p.btcAddress ? new Date(p.btcWindowEndsAt).toISOString() : null,
        btc_txid: p.btcTxid ?? null,
        btc_stage: !p.btcAddress ? 'not_allocated' : p.status === 'paid' ? (p.btcTxid ? 'paid' : 'closed')
            : p.btcTxid ? 'detected' : Date.now() < p.btcWindowEndsAt ? 'awaiting_payment' : 'window_closed',
        usdt_amount: p.usdtAmount,
        usdt_bip21_uri: `liquidnetwork:${p.address}?amount=${p.usdtAmount}&assetid=${USDT_ASSET}`,
        checkout_url: `https://pay.example/pay/${p.id}`,
        ...(created ? { expires_at: new Date(p.expiresAt).toISOString() } : {}),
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
        let m = url.pathname.match(/^\/_mock\/(\w+)\/(accept|pay|revoke|detect|undetect)$/);
        if (m && req.method === 'POST') {
            const p = payments.get(m[1]);
            if (!p) return send(res, 404, { error: 'no such payment' });
            if (m[2] === 'accept') { p.acceptance = 'accepted'; p.txid = randomBytes(32).toString('hex'); }
            if (m[2] === 'pay') { p.status = 'paid'; p.txid ??= randomBytes(32).toString('hex'); }
            if (m[2] === 'revoke') { p.acceptance = 'revoked'; }
            if (m[2] === 'detect') { p.btcTxid = randomBytes(32).toString('hex'); }
            if (m[2] === 'undetect') { p.btcTxid = null; }
            return send(res, 200, view(p));
        }
        m = url.pathname.match(/^\/_mock\/ttl\/(\d+)$/);
        if (m && req.method === 'POST') { TTL_MS = Number(m[1]) * 1000; return send(res, 200, { ttl_s: Number(m[1]) }); }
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
                return send(res, 201, view(payments.get(prev.id), true));
            }
            const amount = Number(body.amount);
            if (!(amount > 0) || !body.currency) return send(res, 400, { error: 'amount and currency are required' });
            if (body.currency !== 'USD') return send(res, 400, { error: 'mock only prices USD' });
            const id = 'pay_' + randomBytes(8).toString('hex');
            const p = {
                id, amount, currency: body.currency, reference: body.reference ?? null, metadata: body.metadata ?? null,
                address: 'lq1qq' + randomBytes(20).toString('hex'),
                usdtAmount: Math.max(0.01, amount - ALLOWANCE).toFixed(2),
                sats: Math.round(amount * SATS_PER_USD), bolt11: 'lnbc' + randomBytes(24).toString('hex'),
                status: 'pending', acceptance: 'none', txid: null,
                createdAt: Date.now(), expiresAt: Date.now() + TTL_MS,
            };
            payments.set(id, p);
            if (key) idem.set(key, { hash: raw, id });
            return send(res, 201, view(p, true));
        }
        m = url.pathname.match(/^\/api\/v1\/payments\/(\w+)\/bitcoin$/);
        if (req.method === 'POST' && m) {
            const p = payments.get(m[1]);
            if (!p) return send(res, 404, { error: 'Payment not found' });
            if (p.status !== 'pending') return send(res, 409, { error: 'payment_not_open', reason: 'payment_not_open' });
            if (p.sats < 20000 || p.sats > 10000000) return send(res, 409, { error: 'bitcoin_not_available', reason: 'amount_out_of_range' });
            if (!p.btcAddress) { p.btcAddress = 'bc1q' + randomBytes(20).toString('hex'); p.btcWindowEndsAt = Date.now() + 6 * TTL_MS; }
            const v = view(p);
            return send(res, 200, { payment_id: p.id, btc_address: v.btc_address, btc_amount_sat: v.btc_amount_sat,
                btc_bip21_uri: v.btc_bip21_uri, btc_window_ends_at: v.btc_window_ends_at, btc_stage: v.btc_stage });
        }
        m = url.pathname.match(/^\/api\/v1\/payments\/(\w+)$/);
        if (req.method === 'GET' && m) {
            const p = payments.get(m[1]);
            return p ? send(res, 200, view(p)) : send(res, 404, { error: 'Payment not found' });
        }
        send(res, 404, { error: 'not found' });
    });
});
server.listen(PORT, process.env.MOCK_HOST ?? '127.0.0.1', () => console.log(`mock AQUA Pay on :${PORT}`));
