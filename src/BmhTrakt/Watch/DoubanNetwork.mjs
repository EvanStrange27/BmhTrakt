import {subscribe} from 'node:diagnostics_channel';
import {getDefaultResultOrder, setDefaultResultOrder} from 'node:dns';

// douban-cli already retries failed reads. If TCP connected but the TLS handshake
// was reset, let its next attempt try a different address order. Never replay a request.
subscribe('undici:client:connectError', ({connectParams, error}) => {
    const host = connectParams?.hostname;
    if (connectParams?.protocol !== 'https:' || typeof host !== 'string' ||
        !(host === 'douban.com' || host.endsWith('.douban.com')) ||
        !['ECONNRESET', 'ECONNABORTED'].includes(error?.code)) return;
    setDefaultResultOrder(getDefaultResultOrder() === 'ipv6first' ? 'ipv4first' : 'ipv6first');
});
