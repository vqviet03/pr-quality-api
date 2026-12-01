// Forwards the workspace's Unix socket (what the runner proxies to) to the app's TCP port inside the sandbox.
// Usage: node bridge.cjs <socket> <port>
const net = require('net');
const fs = require('fs');
const [sock, port] = process.argv.slice(2);
try { fs.unlinkSync(sock); } catch {}
net.createServer((client) => {
  const upstream = net.connect(Number(port), '127.0.0.1');
  client.pipe(upstream).pipe(client);
  const close = () => { client.destroy(); upstream.destroy(); };
  upstream.on('error', close);
  client.on('error', close);
}).listen(sock);
