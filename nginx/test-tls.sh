#!/bin/sh
# Exercise the shipped config against a local echo backend. Requires Docker and OpenSSL.
set -eu
cd "$(dirname "$0")"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir "$tmp/tls" "$tmp/agent-ca"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost \
    -addext 'subjectAltName=DNS:localhost' -keyout "$tmp/tls/privkey.pem" \
    -out "$tmp/tls/fullchain.pem" 2>/dev/null
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=fleet \
    -addext 'basicConstraints=critical,CA:TRUE' -keyout "$tmp/ca.key" \
    -out "$tmp/agent-ca/ca.crt" 2>/dev/null
openssl req -new -newkey rsa:2048 -nodes -subj /CN=TEST123 \
    -keyout "$tmp/client.key" -out "$tmp/client.csr" 2>/dev/null
openssl x509 -req -in "$tmp/client.csr" -days 1 -CA "$tmp/agent-ca/ca.crt" \
    -CAkey "$tmp/ca.key" -CAcreateserial -out "$tmp/client.crt"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=OTHER \
    -keyout "$tmp/other.key" -out "$tmp/other.crt" 2>/dev/null
cat > "$tmp/echo.conf" <<'EOF'
server {
    listen 127.0.0.1:8080;
    add_header Cache-Control private;
    return 200 "$http_x_agent_cert_verified/$http_x_agent_cert_cn";
}
EOF

docker run --rm -i --network none --add-host api:127.0.0.1 \
    -v "$PWD/default.conf:/etc/nginx/conf.d/default.conf:ro" \
    -v "$tmp/echo.conf:/etc/nginx/conf.d/echo.conf:ro" \
    -v "$tmp/tls:/etc/nginx/tls:ro" -v "$tmp/agent-ca:/etc/nginx/agent-ca:ro" \
    -v "$tmp/client.crt:/client.crt:ro" -v "$tmp/client.key:/client.key:ro" \
    -v "$tmp/other.crt:/other.crt:ro" -v "$tmp/other.key:/other.key:ro" \
    --entrypoint sh nginx:1.27-alpine -eu <<'TEST'
nginx -t
nginx
request() {
    expected=$1
    shift
    status=$(curl -4sS --max-time 5 --cacert /etc/nginx/tls/fullchain.pem -D /tmp/headers \
        -o /tmp/body -w '%{http_code}' "$@")
    [ "$status" = "$expected" ] || { cat /tmp/headers /tmp/body; exit 1; }
    tr -d '\r' </tmp/headers >/tmp/clean
    grep -Fxiq 'Server: nginx' /tmp/clean
}
no_hsts() {
    if grep -qi '^Strict-Transport-Security:' /tmp/clean; then exit 1; fi
}
request 200 https://localhost/hosts
no_hsts
request 200 https://localhost/ --tlsv1.2 --tls-max 1.2 --ciphers ECDHE-RSA-AES128-GCM-SHA256
request 200 https://localhost/ --tlsv1.3
# A static-RSA CBC-only client must fail the handshake.
result=0
curl -4s --max-time 5 --cacert /etc/nginx/tls/fullchain.pem --tls-max 1.2 --ciphers AES128-SHA \
    https://localhost/ -o /dev/null || result=$?
[ "$result" = 35 ]

nginx -s quit
for _ in 1 2 3 4 5; do
    [ -e /run/nginx.pid ] || break
    sleep 1
done
[ ! -e /run/nginx.pid ]
mkdir /etc/nginx/hsts.d
echo 'localhost "max-age=31536000";' >/etc/nginx/hsts.d/local.map
nginx -t
nginx
secure() {
    request "$@"
    grep -Fxiq 'Strict-Transport-Security: max-age=31536000' /tmp/clean
    grep -Fxiq 'X-Content-Type-Options: nosniff' /tmp/clean
    grep -Fxiq 'X-Frame-Options: DENY' /tmp/clean
    grep -Fiq "Content-Security-Policy: frame-ancestors 'none'" /tmp/clean
    grep -Fiq 'Permissions-Policy: usb=()' /tmp/clean
    grep -Fxiq 'Referrer-Policy: strict-origin-when-cross-origin' /tmp/clean
}
secure 200 https://localhost/hosts
grep -Fxiq 'Cache-Control: no-cache' /tmp/clean
secure 200 https://localhost/nginx-health
grep -Fxiq 'Content-Type: text/plain' /tmp/clean
secure 403 https://localhost/api/host
secure 403 https://localhost/api/host --cert /other.crt --key /other.key
grep -Fq 'not accepted by the fleet CA' /tmp/body
secure 403 https://localhost/api/remote-control
secure 404 https://localhost/api/integration/unknown
secure 200 https://localhost/api/host --cert /client.crt --key /client.key
grep -Fxq 'SUCCESS/TEST123' /tmp/body
secure 200 https://localhost/api/session --cert /client.crt --key /client.key
grep -Fxq '/' /tmp/body
grep -Fxiq 'Cache-Control: private' /tmp/clean
[ "$(grep -ci '^Cache-Control:' /tmp/clean)" = 1 ]
request 200 https://localhost/ -H 'Host: other.example.org'
no_hsts
request 301 'http://localhost/hosts?test=1'
grep -Fxiq 'Location: https://localhost:8443/hosts?test=1' /tmp/clean
no_hsts
request 200 http://localhost/nginx-health
no_hsts
echo 'TLS, response headers, caching, redirects and client authentication passed.'
TEST
