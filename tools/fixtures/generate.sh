#!/bin/bash
# Generates Technitium DNS Server 15.6.2 config fixtures by driving two upstream containers through the HTTP API.
# porterfx-src has no network; porterfx-main shares its network namespace, so every address involved is loopback.
set -euo pipefail

IMG=technitium/dns-server:15.6.2
SCRIPTS=$(cd "$(dirname "$0")" && pwd)
BASE=${PORTERFX_DIR:-/tmp/porterfx}
OUT=$BASE/out
APPZIP=$BASE/download/AdvancedBlockingApp-v11.2.1.zip

mkdir -p "$OUT" "$BASE/download"
if [ ! -f "$APPZIP" ]; then
  curl -fsSL -o "$APPZIP" https://download.technitium.com/dns/apps/AdvancedBlockingApp-v11.2.1.zip
fi

SRC=porterfx-src
MAIN=porterfx-main

log() { printf '== %s\n' "$*" >&2; }

wait_ready() {
  local c=$1 port=$2 i code
  for i in $(seq 1 90); do
    code=$(docker exec "$c" curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:${port}/" || true)
    if [ "$code" = "200" ]; then return 0; fi
    sleep 1
  done
  echo "server in $c did not answer on $port" >&2
  exit 1
}

check() {
  local what=$1 resp=$2
  if [ "$(jq -r .status <<<"$resp")" != "ok" ]; then
    echo "API $what failed: $resp" >&2
    exit 1
  fi
}

login() {
  local c=$1 port=$2 user=$3 pass=$4 resp
  resp=$(docker exec "$c" curl -sS -X POST "http://127.0.0.1:${port}/api/user/login" --data-urlencode "user=${user}" --data-urlencode "pass=${pass}")
  check "login $user" "$resp"
  jq -r .token <<<"$resp"
}

# api <container> <port> <token> <path> [--data-urlencode k=v ...]
api() {
  local c=$1 port=$2 token=$3 path=$4 resp
  shift 4
  resp=$(docker exec "$c" curl -sS -X POST "http://127.0.0.1:${port}/api/${path}" -H "Authorization: Bearer ${token}" "$@")
  check "$path $*" "$resp"
  printf '%s' "$resp"
}

d() { printf -- '--data-urlencode\n%s\n' "$1"; }

rm -rf "$OUT"
mkdir -p "$OUT"

log "starting source server"
docker run -d --name "$SRC" --network none \
  -e DNS_SERVER_DOMAIN=src.porter.test \
  -e DNS_SERVER_ADMIN_PASSWORD=fixture-src-password \
  -e DNS_SERVER_RECURSION=Deny \
  "$IMG" > /dev/null
wait_ready "$SRC" 5380
TS=$(login "$SRC" 5380 admin fixture-src-password)

log "moving source server to loopback high ports"
api "$SRC" 5380 "$TS" settings/set \
  --data-urlencode dnsServerLocalEndPoints=127.0.0.1:15353 \
  --data-urlencode webServiceLocalAddresses=127.0.0.1 \
  --data-urlencode webServiceHttpPort=15381 > /dev/null
sleep 3
wait_ready "$SRC" 15381

log "creating source zones"
api "$SRC" 15381 "$TS" zones/create --data-urlencode zone=secondary.porter.test --data-urlencode type=Primary > /dev/null
api "$SRC" 15381 "$TS" zones/records/add --data-urlencode zone=secondary.porter.test --data-urlencode domain=www.secondary.porter.test \
  --data-urlencode type=A --data-urlencode ipAddress=192.0.2.20 --data-urlencode ttl=300 > /dev/null
api "$SRC" 15381 "$TS" zones/records/add --data-urlencode zone=secondary.porter.test --data-urlencode domain=secondary.porter.test \
  --data-urlencode type=TXT --data-urlencode 'text=transferred from the primary' > /dev/null
api "$SRC" 15381 "$TS" zones/options/set --data-urlencode zone=secondary.porter.test --data-urlencode zoneTransfer=Allow \
  --data-urlencode notify=None > /dev/null

api "$SRC" 15381 "$TS" zones/create --data-urlencode zone=stub.porter.test --data-urlencode type=Primary > /dev/null
api "$SRC" 15381 "$TS" zones/records/add --data-urlencode zone=stub.porter.test --data-urlencode domain=stub.porter.test \
  --data-urlencode type=NS --data-urlencode nameServer=ns2.stub.porter.test --data-urlencode glue=192.0.2.54 > /dev/null

api "$SRC" 15381 "$TS" zones/create --data-urlencode zone=secfwd.porter.test --data-urlencode type=Forwarder \
  --data-urlencode protocol=Udp --data-urlencode forwarder=192.0.2.53 > /dev/null
api "$SRC" 15381 "$TS" zones/records/add --data-urlencode zone=secfwd.porter.test --data-urlencode domain=host.secfwd.porter.test \
  --data-urlencode type=A --data-urlencode ipAddress=192.0.2.60 > /dev/null
api "$SRC" 15381 "$TS" zones/options/set --data-urlencode zone=secfwd.porter.test --data-urlencode zoneTransfer=Allow > /dev/null

log "starting main server"
docker run -d --name "$MAIN" --network "container:$SRC" \
  -e DNS_SERVER_DOMAIN=porter-fixture.test \
  -e DNS_SERVER_ADMIN_PASSWORD=fixture-admin-password \
  -e DNS_SERVER_RECURSION=Deny \
  "$IMG" > /dev/null
wait_ready "$MAIN" 5380
sleep 2

log "capturing first-start config"
docker cp "$MAIN:/etc/dns" "$OUT/first-start-raw"

TM=$(login "$MAIN" 5380 admin fixture-admin-password)

log "DNS settings"
api "$MAIN" 5380 "$TM" settings/set \
  --data-urlencode defaultRecordTtl=1800 \
  --data-urlencode defaultNsRecordTtl=7200 \
  --data-urlencode defaultSoaRecordTtl=1200 \
  --data-urlencode defaultResponsiblePerson=hostmaster@porter-fixture.test \
  --data-urlencode useSoaSerialDateScheme=true \
  --data-urlencode minSoaRefresh=600 \
  --data-urlencode minSoaRetry=450 \
  --data-urlencode zoneTransferAllowedNetworks=127.0.0.1,192.168.77.0/24 \
  --data-urlencode notifyAllowedNetworks=127.0.0.1 \
  --data-urlencode dnsServerEnableCheckForUpdate=false \
  --data-urlencode dnsAppsEnableAutomaticUpdate=false \
  --data-urlencode ipv6Mode=Enabled \
  --data-urlencode enableUdpSocketPool=true \
  --data-urlencode socketPoolExcludedPorts=15380,15381 \
  --data-urlencode udpPayloadSize=1400 \
  --data-urlencode dnssecValidation=false \
  --data-urlencode eDnsClientSubnet=true \
  --data-urlencode eDnsClientSubnetIPv4PrefixLength=20 \
  --data-urlencode eDnsClientSubnetIPv6PrefixLength=48 \
  --data-urlencode eDnsClientSubnetIpv4Override=203.0.113.0/24 \
  --data-urlencode eDnsClientSubnetIpv6Override=2001:db8:100::/48 \
  --data-urlencode 'qpmPrefixLimitsIPv4=32|600|300|24|6000|3000' \
  --data-urlencode 'qpmPrefixLimitsIPv6=64|1200|600' \
  --data-urlencode qpmLimitSampleMinutes=10 \
  --data-urlencode qpmLimitUdpTruncationPercentage=25 \
  --data-urlencode qpmLimitBypassList=127.0.0.1,192.168.77.0/24 \
  --data-urlencode clientTimeout=3500 \
  --data-urlencode tcpSendTimeout=12000 \
  --data-urlencode tcpReceiveTimeout=13000 \
  --data-urlencode quicIdleTimeout=45000 \
  --data-urlencode quicMaxInboundStreams=50 \
  --data-urlencode listenBacklog=150 \
  --data-urlencode udpSendBufferSizeKB=1024 \
  --data-urlencode udpReceiveBufferSizeKB=4096 \
  --data-urlencode maxConcurrentResolutionsPerCore=80 \
  --data-urlencode enableEDnsClientSubnetSourceAddress=true \
  --data-urlencode enableDnsOverUdpProxy=true \
  --data-urlencode enableDnsOverTcpProxy=true \
  --data-urlencode enableDnsOverHttp=true \
  --data-urlencode enableDnsOverHttpHelpRedirect=false \
  --data-urlencode dnsOverUdpProxyPort=15538 \
  --data-urlencode dnsOverTcpProxyPort=15539 \
  --data-urlencode dnsOverHttpPort=15080 \
  --data-urlencode dnsOverTlsPort=15853 \
  --data-urlencode dnsOverHttpsPort=15443 \
  --data-urlencode dnsOverQuicPort=15854 \
  --data-urlencode 'dnsReverseProxyNetworkACL=127.0.0.1,!10.0.0.0/8,192.168.0.0/16' \
  --data-urlencode dnsOverHttpRealIpHeader=X-Forwarded-For \
  --data-urlencode 'tsigKeys=porter-xfr|cG9ydGVyLWZpeHR1cmUteGZyLWtleS1ub3QtcmVhbA==|hmac-sha256|porter-update|cG9ydGVyLWZpeHR1cmUtdXBkYXRlLWtleS1ub3QtcmVhbA==|hmac-sha512' \
  --data-urlencode recursion=Deny \
  --data-urlencode 'recursionNetworkACL=127.0.0.1,!192.168.77.200,192.168.77.0/24' \
  --data-urlencode randomizeName=true \
  --data-urlencode qnameMinimization=false \
  --data-urlencode locallyServedDnsZones=false \
  --data-urlencode resolverRetries=3 \
  --data-urlencode resolverTimeout=1800 \
  --data-urlencode resolverConcurrency=3 \
  --data-urlencode resolverMaxStackCount=20 \
  --data-urlencode serveStale=false \
  --data-urlencode serveStaleTtl=86400 \
  --data-urlencode serveStaleAnswerTtl=20 \
  --data-urlencode serveStaleResetTtl=40 \
  --data-urlencode serveStaleMaxWaitTime=900 \
  --data-urlencode cacheMaximumEntries=25000 \
  --data-urlencode cacheMinimumRecordTtl=30 \
  --data-urlencode cacheMaximumRecordTtl=43200 \
  --data-urlencode cacheNegativeRecordTtl=120 \
  --data-urlencode cacheFailureRecordTtl=30 \
  --data-urlencode enableCachePrefetch=false \
  --data-urlencode cachePrefetchEligibility=5 \
  --data-urlencode cachePrefetchTrigger=12 \
  --data-urlencode enableBlocking=false \
  --data-urlencode allowTxtBlockingReport=false \
  --data-urlencode blockingBypassList=192.168.77.5 \
  --data-urlencode blockingType=CustomAddress \
  --data-urlencode customBlockingAddresses=192.0.2.123,2001:db8::123 \
  --data-urlencode blockingAnswerTtl=60 \
  --data-urlencode proxyType=Socks5 \
  --data-urlencode proxyAddress=192.0.2.80 \
  --data-urlencode proxyPort=1080 \
  --data-urlencode proxyUsername=fixture-user \
  --data-urlencode proxyPassword=fixture-proxy-password \
  --data-urlencode proxyBypass=127.0.0.0/8,192.168.0.0/16,home.porter.test \
  --data-urlencode 'forwarders=dns1.porter.test (192.0.2.1),192.0.2.2' \
  --data-urlencode forwarderProtocol=Tls \
  --data-urlencode concurrentForwarding=false \
  --data-urlencode forwarderRetries=2 \
  --data-urlencode forwarderTimeout=1500 \
  --data-urlencode forwarderConcurrency=1 \
  --data-urlencode loggingType=File \
  --data-urlencode ignoreResolverLogs=true \
  --data-urlencode logQueries=true \
  --data-urlencode noStackTrace=true \
  --data-urlencode useLocalTime=true \
  --data-urlencode logFolder=porter-logs \
  --data-urlencode maxLogFileDays=45 \
  --data-urlencode maxStatFileDays=90 > "$OUT/settings-response.json"

log "auth"
api "$MAIN" 5380 "$TM" admin/groups/create --data-urlencode 'group=Home Admins' --data-urlencode 'description=People who run the home network' > /dev/null
api "$MAIN" 5380 "$TM" admin/users/create --data-urlencode user=alice --data-urlencode pass=fixture-alice-password --data-urlencode 'displayName=Alice Example' > /dev/null
api "$MAIN" 5380 "$TM" admin/users/set --data-urlencode user=alice --data-urlencode sessionTimeoutSeconds=7200 \
  --data-urlencode 'memberOfGroups=Home Admins,DNS Administrators' > /dev/null
api "$MAIN" 5380 "$TM" admin/users/create --data-urlencode user=bob --data-urlencode pass=fixture-bob-password --data-urlencode 'displayName=Bob Example' > /dev/null
api "$MAIN" 5380 "$TM" admin/users/set --data-urlencode user=bob --data-urlencode disabled=true --data-urlencode 'memberOfGroups=Everyone' > /dev/null
api "$MAIN" 5380 "$TM" admin/permissions/set --data-urlencode section=Dashboard \
  --data-urlencode 'groupPermissions=Administrators|true|true|true|Home Admins|true|false|false|Everyone|true|false|false' \
  --data-urlencode 'userPermissions=bob|true|false|false' > /dev/null
api "$MAIN" 5380 "$TM" admin/sso/set \
  --data-urlencode ssoEnabled=true \
  --data-urlencode ssoAuthority=https://sso.porter.test/realms/home \
  --data-urlencode ssoClientId=porterdns \
  --data-urlencode ssoClientSecret=fixture-client-secret-not-real \
  --data-urlencode ssoAllowSignup=true \
  --data-urlencode ssoAllowSignupOnlyForMappedUsers=true \
  --data-urlencode 'ssoGroupMap=dns-admins|Administrators|home-users|Home Admins' > /dev/null
api "$MAIN" 5380 "$TM" admin/sso/users/create --data-urlencode user=carol --data-urlencode 'displayName=Carol Example' \
  --data-urlencode ssoIdentifier=7f1c2a9e-0000-4000-8000-000000000001 --data-urlencode 'memberOfGroups=Home Admins' > /dev/null

TA=$(login "$MAIN" 5380 alice fixture-alice-password)
INIT=$(api "$MAIN" 5380 "$TA" user/2fa/init)
export TOTP_SECRET
TOTP_SECRET=$(jq -r .response.secret <<<"$INIT")
CODE=$(python3 -I -c '
import base64, hmac, hashlib, os, struct, time
s = os.environ["TOTP_SECRET"].upper()
key = base64.b32decode(s + "=" * (-len(s) % 8))
h = hmac.new(key, struct.pack(">Q", int(time.time()) // 30), hashlib.sha1).digest()
o = h[-1] & 15
print("%06d" % ((struct.unpack(">I", h[o:o + 4])[0] & 0x7fffffff) % 1000000))
')
api "$MAIN" 5380 "$TA" user/2fa/enable --data-urlencode "totp=$CODE" > /dev/null

api "$MAIN" 5380 "$TM" admin/sessions/createToken --data-urlencode user=admin --data-urlencode tokenName=fixture-admin-token > "$OUT/admin-token.json"
api "$MAIN" 5380 "$TM" admin/sessions/createToken --data-urlencode user=alice --data-urlencode tokenName=fixture-alice-token > "$OUT/alice-token.json"
TT=$(jq -r .response.token "$OUT/admin-token.json")

log "zones"
Z=primary.porter.test
add() { api "$MAIN" 5380 "$TT" zones/records/add --data-urlencode "zone=$Z" "$@" > /dev/null; }
api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=$Z --data-urlencode type=Primary > /dev/null
add --data-urlencode domain=www.$Z --data-urlencode type=A --data-urlencode ipAddress=192.0.2.10 --data-urlencode ttl=600 --data-urlencode 'comments=web server, first address'
add --data-urlencode domain=www.$Z --data-urlencode type=A --data-urlencode ipAddress=192.0.2.11 --data-urlencode ttl=600
add --data-urlencode domain=www.$Z --data-urlencode type=AAAA --data-urlencode ipAddress=2001:db8::10 --data-urlencode ptr=true --data-urlencode createPtrZone=true
add --data-urlencode domain=blog.$Z --data-urlencode type=CNAME --data-urlencode cname=www.$Z --data-urlencode 'comments=points at www'
add --data-urlencode domain=$Z --data-urlencode type=MX --data-urlencode preference=10 --data-urlencode exchange=mail.$Z
add --data-urlencode domain=mail.$Z --data-urlencode type=A --data-urlencode ipAddress=192.0.2.25 --data-urlencode ptr=true --data-urlencode createPtrZone=true
add --data-urlencode domain=$Z --data-urlencode type=TXT --data-urlencode 'text=v=spf1 mx -all'
add --data-urlencode domain=multi.$Z --data-urlencode type=TXT --data-urlencode $'text=first string\nsecond string' --data-urlencode splitText=true
add --data-urlencode domain=_sip._tcp.$Z --data-urlencode type=SRV --data-urlencode priority=10 --data-urlencode weight=60 --data-urlencode port=5060 --data-urlencode target=sip.$Z
add --data-urlencode domain=$Z --data-urlencode type=CAA --data-urlencode flags=0 --data-urlencode tag=issue --data-urlencode value=letsencrypt.org
add --data-urlencode domain=sub.$Z --data-urlencode type=NS --data-urlencode nameServer=ns1.sub.$Z --data-urlencode glue=192.0.2.53
add --data-urlencode domain=sub.$Z --data-urlencode type=DS --data-urlencode keyTag=12345 --data-urlencode algorithm=ECDSAP256SHA256 \
  --data-urlencode digestType=SHA256 --data-urlencode digest=2BB183AF5F22588179A53B0A98631FAD1A292118D3C0DD8D1E0A45E3A7C9A9E1
add --data-urlencode domain=host.$Z --data-urlencode type=SSHFP --data-urlencode sshfpAlgorithm=Ed25519 --data-urlencode sshfpFingerprintType=SHA256 \
  --data-urlencode sshfpFingerprint=0F4D6A1B2C3D4E5F60718293A4B5C6D7E8F9011223344556677889900AABBCCD
add --data-urlencode domain=_443._tcp.www.$Z --data-urlencode type=TLSA --data-urlencode tlsaCertificateUsage=DANE-EE --data-urlencode tlsaSelector=SPKI \
  --data-urlencode tlsaMatchingType=SHA2-256 --data-urlencode tlsaCertificateAssociationData=8D02536C887482BC34FF54E41D2BA659BF85B341A0A20AFADB5813DCFBCF286D
add --data-urlencode domain=$Z --data-urlencode type=HTTPS --data-urlencode svcPriority=1 --data-urlencode svcTargetName=. --data-urlencode 'svcParams=alpn|h2,h3'
add --data-urlencode domain=_dns.$Z --data-urlencode type=SVCB --data-urlencode svcPriority=1 --data-urlencode svcTargetName=dns.$Z --data-urlencode 'svcParams=alpn|dot|port|853'
add --data-urlencode domain=_http._tcp.$Z --data-urlencode type=URI --data-urlencode uriPriority=10 --data-urlencode uriWeight=1 --data-urlencode uri=https://www.$Z/
add --data-urlencode domain=sip.$Z --data-urlencode type=NAPTR --data-urlencode naptrOrder=100 --data-urlencode naptrPreference=10 --data-urlencode naptrFlags=S \
  --data-urlencode naptrServices=SIP+D2T --data-urlencode naptrRegexp= --data-urlencode naptrReplacement=_sip._tcp.$Z
add --data-urlencode domain=olddept.$Z --data-urlencode type=DNAME --data-urlencode dname=newdept.$Z
add --data-urlencode domain=alias.$Z --data-urlencode type=ANAME --data-urlencode aname=www.$Z
add --data-urlencode domain=$Z --data-urlencode type=RP --data-urlencode mailbox=hostmaster@porter-fixture.test --data-urlencode txtDomain=info.$Z
add --data-urlencode domain=opaque.$Z --data-urlencode type=TYPE65400 --data-urlencode rdata=0A0B0C0D
add --data-urlencode domain=expiring.$Z --data-urlencode type=A --data-urlencode ipAddress=192.0.2.40 --data-urlencode expiryTtl=157680000 --data-urlencode 'comments=expires in five years'
add --data-urlencode domain=disabled-host.$Z --data-urlencode type=A --data-urlencode ipAddress=192.0.2.99 --data-urlencode 'comments=turned off'
api "$MAIN" 5380 "$TT" zones/records/update --data-urlencode zone=$Z --data-urlencode domain=disabled-host.$Z --data-urlencode type=A \
  --data-urlencode ipAddress=192.0.2.99 --data-urlencode disable=true --data-urlencode 'comments=turned off' > /dev/null
api "$MAIN" 5380 "$TT" zones/options/set --data-urlencode zone=$Z \
  --data-urlencode queryAccess=UseSpecifiedNetworkACL --data-urlencode 'queryAccessNetworkACL=127.0.0.1,!192.168.77.200,192.168.77.0/24' \
  --data-urlencode zoneTransfer=UseSpecifiedNetworkACL --data-urlencode zoneTransferNetworkACL=127.0.0.1 \
  --data-urlencode zoneTransferTsigKeyNames=porter-xfr \
  --data-urlencode notify=SpecifiedNameServers --data-urlencode notifyNameServers=127.0.0.1 \
  --data-urlencode update=UseSpecifiedNetworkACL --data-urlencode updateNetworkACL=127.0.0.1 \
  --data-urlencode "updateSecurityPolicies=porter-update|*.$Z|A,AAAA|porter-update|$Z|TXT" > /dev/null

api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=signed.porter.test --data-urlencode type=Primary > /dev/null
api "$MAIN" 5380 "$TT" zones/records/add --data-urlencode zone=signed.porter.test --data-urlencode domain=www.signed.porter.test \
  --data-urlencode type=A --data-urlencode ipAddress=192.0.2.30 > /dev/null
api "$MAIN" 5380 "$TT" zones/dnssec/sign --data-urlencode zone=signed.porter.test --data-urlencode algorithm=ECDSA --data-urlencode curve=P256 \
  --data-urlencode dnsKeyTtl=3600 --data-urlencode zskRolloverDays=0 --data-urlencode nxProof=NSEC3 --data-urlencode iterations=0 \
  --data-urlencode saltLength=0 > /dev/null

api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=disabled.porter.test --data-urlencode type=Primary > /dev/null
api "$MAIN" 5380 "$TT" zones/disable --data-urlencode zone=disabled.porter.test > /dev/null

api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=secondary.porter.test --data-urlencode type=Secondary \
  --data-urlencode primaryNameServerAddresses=127.0.0.1:15353 --data-urlencode zoneTransferProtocol=Tcp > /dev/null
api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=stub.porter.test --data-urlencode type=Stub \
  --data-urlencode primaryNameServerAddresses=127.0.0.1:15353 > /dev/null
api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=forward.porter.test --data-urlencode type=Forwarder \
  --data-urlencode protocol=Udp --data-urlencode forwarder=192.0.2.53 --data-urlencode dnssecValidation=false > /dev/null
api "$MAIN" 5380 "$TT" zones/records/add --data-urlencode zone=forward.porter.test --data-urlencode domain=forward.porter.test \
  --data-urlencode type=FWD --data-urlencode protocol=Tls --data-urlencode 'forwarder=dns2.porter.test (192.0.2.54:853)' \
  --data-urlencode forwarderPriority=1 --data-urlencode 'comments=fallback over TLS' > /dev/null
api "$MAIN" 5380 "$TT" zones/records/add --data-urlencode zone=forward.porter.test --data-urlencode domain=override.forward.porter.test \
  --data-urlencode type=A --data-urlencode ipAddress=192.0.2.70 > /dev/null

api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=catalog.porter.test --data-urlencode type=Catalog > /dev/null
api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=member.porter.test --data-urlencode type=Primary --data-urlencode catalog=catalog.porter.test > /dev/null
api "$MAIN" 5380 "$TT" zones/records/add --data-urlencode zone=member.porter.test --data-urlencode domain=www.member.porter.test \
  --data-urlencode type=A --data-urlencode ipAddress=192.0.2.80 > /dev/null
api "$MAIN" 5380 "$TT" zones/create --data-urlencode zone=secfwd.porter.test --data-urlencode type=SecondaryForwarder \
  --data-urlencode primaryNameServerAddresses=127.0.0.1:15353 --data-urlencode zoneTransferProtocol=Tcp > /dev/null

log "DHCP"
api "$MAIN" 5380 "$TT" dhcp/scopes/set \
  --data-urlencode name=Home \
  --data-urlencode startingAddress=192.168.77.100 \
  --data-urlencode endingAddress=192.168.77.199 \
  --data-urlencode subnetMask=255.255.255.0 \
  --data-urlencode leaseTimeDays=1 \
  --data-urlencode leaseTimeHours=2 \
  --data-urlencode leaseTimeMinutes=30 \
  --data-urlencode offerDelayTime=50 \
  --data-urlencode pingCheckEnabled=true \
  --data-urlencode pingCheckTimeout=800 \
  --data-urlencode pingCheckRetries=3 \
  --data-urlencode domainName=home.porter.test \
  --data-urlencode domainSearchList=home.porter.test,porter.test \
  --data-urlencode dnsUpdates=true \
  --data-urlencode dnsOverwriteForDynamicLease=true \
  --data-urlencode dnsTtl=300 \
  --data-urlencode serverAddress=192.168.77.2 \
  --data-urlencode serverHostName=tftp.home.porter.test \
  --data-urlencode bootFileName=pxelinux.0 \
  --data-urlencode routerAddress=192.168.77.1 \
  --data-urlencode useThisDnsServer=false \
  --data-urlencode dnsServers=192.168.77.2,192.168.77.3 \
  --data-urlencode winsServers=192.168.77.4 \
  --data-urlencode ntpServers=192.168.77.5 \
  --data-urlencode 'staticRoutes=10.20.0.0|255.255.0.0|192.168.77.254' \
  --data-urlencode 'vendorInfo=PorterVendor|01:02:03:04' \
  --data-urlencode capwapAcIpAddresses=192.168.77.6 \
  --data-urlencode tftpServerAddresses=192.168.77.7 \
  --data-urlencode 'genericOptions=252|68:74:74:70:3a:2f:2f:77:70:61:64' \
  --data-urlencode 'exclusions=192.168.77.150|192.168.77.159' \
  --data-urlencode 'reservedLeases=printer|00-11-22-33-44-55|192.168.77.20|office printer|nas|00-11-22-33-44-66|192.168.77.21|' \
  --data-urlencode allowOnlyReservedLeases=false \
  --data-urlencode blockLocallyAdministeredMacAddresses=true \
  --data-urlencode ignoreClientIdentifierOption=true > /dev/null
api "$MAIN" 5380 "$TT" dhcp/scopes/addReservedLease --data-urlencode name=Home --data-urlencode hardwareAddress=00:11:22:33:44:77 \
  --data-urlencode ipAddress=192.168.77.22 --data-urlencode hostName=tv --data-urlencode 'comments=living room' > /dev/null

log "Advanced Blocking app"
docker cp "$APPZIP" "$MAIN:/tmp/app.zip"
resp=$(docker exec "$MAIN" curl -sS -X POST "http://127.0.0.1:5380/api/apps/install?name=Advanced%20Blocking" -H "Authorization: Bearer $TT" -F "file=@/tmp/app.zip")
check apps/install "$resp"
docker cp "$SCRIPTS/advanced-blocking.json" "$MAIN:/tmp/advanced-blocking.json"
resp=$(docker exec "$MAIN" curl -sS -X POST "http://127.0.0.1:5380/api/apps/config/set?name=Advanced%20Blocking" -H "Authorization: Bearer $TT" --data-urlencode "config@/tmp/advanced-blocking.json")
check apps/config/set "$resp"

log "waiting for zone transfers"
sleep 15
api "$MAIN" 5380 "$TT" zones/list > "$OUT/zones-list.json"
api "$MAIN" 5380 "$TT" zones/records/get --data-urlencode zone=secondary.porter.test --data-urlencode domain=secondary.porter.test --data-urlencode listZone=true > "$OUT/secondary-records.json"
api "$MAIN" 5380 "$TT" zones/records/get --data-urlencode zone=secfwd.porter.test --data-urlencode domain=secfwd.porter.test --data-urlencode listZone=true > "$OUT/secfwd-records.json"
api "$MAIN" 5380 "$TT" zones/records/get --data-urlencode zone=stub.porter.test --data-urlencode domain=stub.porter.test --data-urlencode listZone=true > "$OUT/stub-records.json"

log "copying rejected zone types, then deleting them"
mkdir -p "$OUT/catalog-zone/zones" "$OUT/secondary-forwarder-zone/zones"
sleep 6
docker cp "$MAIN:/etc/dns/zones/catalog.porter.test.zone" "$OUT/catalog-zone/zones/"
docker cp "$MAIN:/etc/dns/zones/member.porter.test.zone" "$OUT/catalog-zone/zones/"
docker cp "$MAIN:/etc/dns/zones/secfwd.porter.test.zone" "$OUT/secondary-forwarder-zone/zones/"
api "$MAIN" 5380 "$TT" zones/delete --data-urlencode zone=member.porter.test > /dev/null
api "$MAIN" 5380 "$TT" zones/delete --data-urlencode zone=catalog.porter.test > /dev/null
api "$MAIN" 5380 "$TT" zones/delete --data-urlencode zone=secfwd.porter.test > /dev/null

log "web service settings, moving main server to loopback high ports"
api "$MAIN" 5380 "$TT" settings/set \
  --data-urlencode dnsServerLocalEndPoints=127.0.0.1:15354 \
  --data-urlencode webServiceLocalAddresses=127.0.0.1 \
  --data-urlencode webServiceHttpPort=15380 \
  --data-urlencode webServiceTlsPort=15444 \
  --data-urlencode webServiceEnableHttp3=true \
  --data-urlencode webServiceEnableHttpUnixSocket=true \
  --data-urlencode webServiceHttpUnixSocket=/etc/dns/porter-web.sock \
  --data-urlencode 'webServiceReverseProxyAddresses=127.0.0.1,!10.0.0.0/8,192.168.77.0/24' \
  --data-urlencode webServiceRealIpHeader=X-Forwarded-For \
  --data-urlencode "webServiceCspFrameAncestorsHeader='self'" > /dev/null
sleep 3
wait_ready "$MAIN" 15380

log "signing out login sessions"
api "$MAIN" 15380 "$TA" user/logout > /dev/null
api "$MAIN" 15380 "$TM" user/logout > /dev/null
api "$MAIN" 15380 "$TT" admin/sessions/list > "$OUT/sessions.json"

sleep 7
log "stopping main server"
docker stop -t 30 "$MAIN" > /dev/null
docker logs "$MAIN" > "$OUT/main-console.log" 2>&1 || true
docker cp "$MAIN:/etc/dns" "$OUT/main-raw"
docker stop -t 30 "$SRC" > /dev/null
log "done"
