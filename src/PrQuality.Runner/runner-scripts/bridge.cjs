// Forwards the workspace's Unix socket (what the runner proxies to) to the app's TCP port inside the sandbox.
// Usage: node bridge.cjs <socket> <port>
const net = require('net');
const fs = require('fs');
const http = require('http');
const [sock, port, backendPort] = process.argv.slice(2);
try { fs.unlinkSync(sock); } catch {}

function tcp(client) {
  const upstream = net.connect(Number(port), '127.0.0.1');
  client.pipe(upstream).pipe(client);
  const close = () => { client.destroy(); upstream.destroy(); };
  upstream.on('error', close);
  client.on('error', close);
}

if (!backendPort) {
  net.createServer(tcp).listen(sock);
} else {
  const backend = /^\/__runbox_backend(?=\/|\?|$)/;
  const proxy = http.createServer((request, response) => {
    const isBackend = backend.test(request.url);
    const path = isBackend ? request.url.replace(backend, '') : request.url;
    const upstream = http.request({
      hostname: '127.0.0.1', port: Number(isBackend ? backendPort : port),
      path: path.startsWith('/') ? path : '/' + path, method: request.method, headers: request.headers,
    }, (reply) => {
      response.writeHead(reply.statusCode, reply.headers);
      reply.on('error', () => response.destroy());
      reply.pipe(response);
    });
    upstream.on('error', () => {
      if (response.headersSent) response.destroy();
      else { response.writeHead(502); response.end('Workspace service unavailable'); }
    });
    response.on('close', () => upstream.destroy());
    request.pipe(upstream);
  });
  proxy.listen(sock);
}
