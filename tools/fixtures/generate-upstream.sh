#!/usr/bin/env bash
# Regenerates the config fixtures under DnsServerCore.Tests/Fixtures/upstream-15.6.2 by running the
# upstream Technitium image, changing settings away from their defaults through its HTTP API, and
# copying out the config folder it writes. Needs Docker and network access to pull the image and
# the Advanced Blocking app from the upstream app store.
set -euo pipefail

VERSION="${1:-15.6.2}"
IMAGE="technitium/dns-server:${VERSION}"
PORT=15380
PEER_PORT=15381
NAME="porterdns-fixtures-${VERSION}"
PEER="${NAME}-peer"
NET="${NAME}-net"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT="${REPO_ROOT}/DnsServerCore.Tests/Fixtures/upstream-${VERSION}"
WORK="$(mktemp -d)"
API="http://127.0.0.1:${PORT}/api"

cleanup() {
    docker rm -f "${NAME}" "${PEER}" >/dev/null 2>&1 || true
    docker network rm "${NET}" >/dev/null 2>&1 || true
    # The container writes as root, so remove its files from inside a container.
    docker run --rm -v "${WORK}:/work" --entrypoint /bin/sh "${IMAGE}" -c 'rm -rf /work/*' >/dev/null 2>&1 || true
    rmdir "${WORK}" 2>/dev/null || true
}
trap cleanup EXIT

# call <path> [curl args...]: POSTs to the API with the session token and fails unless status is ok.
call() {
    local path="$1"
    shift
    local body
    body="$(curl -sS -X POST "${API}/${path}" -H "Authorization: Bearer ${TOKEN}" "$@")"
    if [[ "${body}" != *'"status":"ok"'* ]]; then
        echo "API call ${path} failed: ${body}" >&2
        exit 1
    fi
    printf '%s' "${body}"
}

# login <api base>: waits for the web service and prints a session token.
login() {
    local base="$1"
    local body=""
    for _ in $(seq 1 60); do
        if body="$(curl -sf "${base}/user/login?user=admin&pass=admin" 2>/dev/null)"; then
            break
        fi
        sleep 1
    done
    local token
    token="$(printf '%s' "${body}" | grep -o '"token":"[^"]*"' | head -n1 | cut -d'"' -f4)"
    if [[ -z "${token}" ]]; then
        echo "Login to ${base} failed" >&2
        exit 1
    fi
    printf '%s' "${token}"
}

docker network create "${NET}" >/dev/null

# The peer is the primary server that the secondary and stub zones transfer from.
docker run -d --name "${PEER}" --network "${NET}" \
    -p "127.0.0.1:${PEER_PORT}:5380" \
    -e DNS_SERVER_ADMIN_PASSWORD=admin \
    "${IMAGE}" >/dev/null

mkdir -p "${WORK}/config"
docker run -d --name "${NAME}" --network "${NET}" \
    -p "127.0.0.1:${PORT}:5380" \
    -e DNS_SERVER_DOMAIN=fixture-server \
    -e DNS_SERVER_ADMIN_PASSWORD=admin \
    -v "${WORK}/config:/etc/dns" \
    "${IMAGE}" >/dev/null

PEER_IP="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "${PEER}")"

API="http://127.0.0.1:${PEER_PORT}/api"
TOKEN="$(login "${API}")"
call settings/set --data-urlencode 'tsigKeys=transfer-key|c2VjcmV0LWtleS1vbmU=|hmac-sha256' >/dev/null
for zone in secondary.fixture.test stub.fixture.test; do
    call zones/create --data-urlencode "zone=${zone}" --data-urlencode 'type=Primary' >/dev/null
    call zones/records/add --data-urlencode "zone=${zone}" --data-urlencode "domain=host.${zone}" \
        --data-urlencode 'type=A' --data-urlencode 'ipAddress=192.168.50.60' >/dev/null
    call zones/options/set --data-urlencode "zone=${zone}" --data-urlencode 'zoneTransfer=Allow' >/dev/null
done

API="http://127.0.0.1:${PORT}/api"
TOKEN="$(login "${API}")"

# Secondary and stub zones transfer from the peer now, because the proxy and source address
# settings below make the peer unreachable.
call settings/set --data-urlencode 'tsigKeys=transfer-key|c2VjcmV0LWtleS1vbmU=|hmac-sha256' >/dev/null
call zones/create --data-urlencode 'zone=secondary.fixture.test' --data-urlencode 'type=Secondary' \
    --data-urlencode "primaryNameServerAddresses=${PEER_IP}" --data-urlencode 'zoneTransferProtocol=Tcp' \
    --data-urlencode 'tsigKeyName=transfer-key' >/dev/null
call zones/create --data-urlencode 'zone=stub.fixture.test' --data-urlencode 'type=Stub' \
    --data-urlencode "primaryNameServerAddresses=${PEER_IP}" >/dev/null
# Advanced Blocking app from the upstream store, with a config that uses every section. Installed
# before the proxy setting below, which would route the download through an unreachable proxy.
STORE="$(call apps/listStoreApps)"
AB_URL="$(printf '%s' "${STORE}" | grep -o '"name":"Advanced Blocking"[^}]*"url":"[^"]*"' | grep -o '"url":"[^"]*"' | cut -d'"' -f4)"
if [[ -z "${AB_URL}" ]]; then
    echo "Advanced Blocking app not found in the store listing" >&2
    exit 1
fi
call apps/downloadAndInstall --data-urlencode 'name=Advanced Blocking' --data-urlencode "url=${AB_URL}" >/dev/null
call apps/config/set --data-urlencode 'name=Advanced Blocking' \
    --data-urlencode "config@${REPO_ROOT}/tools/fixtures/advanced-blocking.json" >/dev/null

# Give the secondary zone time to finish its first transfer.
sleep 5

# dns.config and log.config: every setting moved off its default where that needs no certificate,
# no extra listener, and no web service restart.
call settings/set \
    --data-urlencode 'dnsServerDomain=fixture-server.home' \
    --data-urlencode 'dnsServerIPv4SourceAddresses=192.168.50.0/24' \
    --data-urlencode 'defaultRecordTtl=1800' \
    --data-urlencode 'defaultNsRecordTtl=7200' \
    --data-urlencode 'defaultSoaRecordTtl=1200' \
    --data-urlencode 'defaultResponsiblePerson=hostmaster@fixture.home' \
    --data-urlencode 'useSoaSerialDateScheme=true' \
    --data-urlencode 'minSoaRefresh=600' \
    --data-urlencode 'minSoaRetry=400' \
    --data-urlencode 'zoneTransferAllowedNetworks=192.168.50.10,10.0.0.0/8' \
    --data-urlencode 'notifyAllowedNetworks=192.168.50.11' \
    --data-urlencode 'ipv6Mode=Enabled' \
    --data-urlencode 'enableUdpSocketPool=true' \
    --data-urlencode 'socketPoolExcludedPorts=5353,8053' \
    --data-urlencode 'udpPayloadSize=1400' \
    --data-urlencode 'dnssecValidation=false' \
    --data-urlencode 'eDnsClientSubnet=true' \
    --data-urlencode 'eDnsClientSubnetIPv4PrefixLength=20' \
    --data-urlencode 'eDnsClientSubnetIPv6PrefixLength=48' \
    --data-urlencode 'eDnsClientSubnetIpv4Override=203.0.113.0/24' \
    --data-urlencode 'eDnsClientSubnetIpv6Override=2001:db8::/48' \
    --data-urlencode 'qpmPrefixLimitsIPv4=32|600|300|24|6000|3000' \
    --data-urlencode 'qpmPrefixLimitsIPv6=64|1200|600' \
    --data-urlencode 'qpmLimitSampleMinutes=3' \
    --data-urlencode 'qpmLimitUdpTruncationPercentage=25' \
    --data-urlencode 'qpmLimitBypassList=192.168.50.1,127.0.0.0/8' \
    --data-urlencode 'clientTimeout=3000' \
    --data-urlencode 'tcpSendTimeout=12000' \
    --data-urlencode 'tcpReceiveTimeout=13000' \
    --data-urlencode 'quicIdleTimeout=45000' \
    --data-urlencode 'quicMaxInboundStreams=50' \
    --data-urlencode 'listenBacklog=200' \
    --data-urlencode 'udpSendBufferSizeKB=1024' \
    --data-urlencode 'udpReceiveBufferSizeKB=4096' \
    --data-urlencode 'maxConcurrentResolutionsPerCore=8' \
    --data-urlencode 'webServiceReverseProxyAddresses=192.168.50.2,!192.168.60.0/24' \
    --data-urlencode 'webServiceRealIpHeader=X-Forwarded-For' \
    --data-urlencode 'webServiceCspFrameAncestorsHeader=frame-ancestors '"'"'self'"'"' https://porter.home' \
    --data-urlencode 'enableDnsOverHttpHelpRedirect=false' \
    --data-urlencode 'dnsOverUdpProxyPort=5381' \
    --data-urlencode 'dnsOverTcpProxyPort=5382' \
    --data-urlencode 'dnsOverHttpPort=8053' \
    --data-urlencode 'dnsOverTlsPort=8853' \
    --data-urlencode 'dnsOverHttpsPort=8443' \
    --data-urlencode 'dnsOverQuicPort=8854' \
    --data-urlencode 'dnsReverseProxyNetworkACL=192.168.50.3,!0.0.0.0/0' \
    --data-urlencode 'dnsOverHttpRealIpHeader=X-Real-IP' \
    --data-urlencode 'tsigKeys=transfer-key|c2VjcmV0LWtleS1vbmU=|hmac-sha256|notify-key|c2VjcmV0LWtleS10d28=|hmac-sha512' \
    --data-urlencode 'recursion=UseSpecifiedNetworkACL' \
    --data-urlencode 'recursionNetworkACL=!192.168.99.0/24,192.168.0.0/16,10.0.0.0/8' \
    --data-urlencode 'randomizeName=true' \
    --data-urlencode 'qnameMinimization=false' \
    --data-urlencode 'locallyServedDnsZones=false' \
    --data-urlencode 'resolverRetries=3' \
    --data-urlencode 'resolverTimeout=1500' \
    --data-urlencode 'resolverConcurrency=3' \
    --data-urlencode 'resolverMaxStackCount=12' \
    --data-urlencode 'saveCache=false' \
    --data-urlencode 'serveStale=false' \
    --data-urlencode 'serveStaleTtl=86400' \
    --data-urlencode 'serveStaleAnswerTtl=20' \
    --data-urlencode 'serveStaleResetTtl=60' \
    --data-urlencode 'serveStaleMaxWaitTime=900' \
    --data-urlencode 'cacheMaximumEntries=25000' \
    --data-urlencode 'cacheMinimumRecordTtl=30' \
    --data-urlencode 'cacheMaximumRecordTtl=43200' \
    --data-urlencode 'cacheNegativeRecordTtl=120' \
    --data-urlencode 'cacheFailureRecordTtl=15' \
    --data-urlencode 'cachePrefetchEligibility=4' \
    --data-urlencode 'cachePrefetchTrigger=6' \
    --data-urlencode 'cachePrefetchSampleIntervalInMinutes=10' \
    --data-urlencode 'cachePrefetchSampleEligibilityHitsPerHour=60' \
    --data-urlencode 'enableBlocking=true' \
    --data-urlencode 'allowTxtBlockingReport=false' \
    --data-urlencode 'blockingBypassList=192.168.50.4' \
    --data-urlencode 'blockingType=CustomAddress' \
    --data-urlencode 'blockingAnswerTtl=45' \
    --data-urlencode 'customBlockingAddresses=192.168.50.250,fd00::250' \
    --data-urlencode 'blockListUrls=http://192.0.2.1/hosts.txt,http://192.0.2.1/plain.txt' \
    --data-urlencode 'blockListUpdateIntervalHours=48' \
    --data-urlencode 'proxyType=Socks5' \
    --data-urlencode 'proxyAddress=192.168.50.5' \
    --data-urlencode 'proxyPort=1080' \
    --data-urlencode 'proxyUsername=proxyuser' \
    --data-urlencode 'proxyPassword=proxypass' \
    --data-urlencode 'proxyBypass=127.0.0.0/8,169.254.0.0/16,fe80::/10,::1,localhost,home' \
    --data-urlencode 'forwarders=192.168.50.6,192.168.50.7:5353' \
    --data-urlencode 'forwarderProtocol=Tcp' \
    --data-urlencode 'concurrentForwarding=false' \
    --data-urlencode 'forwarderRetries=2' \
    --data-urlencode 'forwarderTimeout=1800' \
    --data-urlencode 'forwarderConcurrency=4' \
    --data-urlencode 'loggingType=File' \
    --data-urlencode 'logFolder=fixture-logs' \
    --data-urlencode 'ignoreResolverLogs=true' \
    --data-urlencode 'logQueries=true' \
    --data-urlencode 'noStackTrace=true' \
    --data-urlencode 'useLocalTime=true' \
    --data-urlencode 'maxLogFileDays=30' \
    --data-urlencode 'enableInMemoryStats=false' \
    --data-urlencode 'maxStatFileDays=90' >/dev/null

# allowed.config and blocked.config
call allowed/add --data-urlencode 'domain=allowed.fixture.test' >/dev/null
call allowed/add --data-urlencode 'domain=also-allowed.fixture.test' >/dev/null
call blocked/add --data-urlencode 'domain=blocked.fixture.test' >/dev/null
call blocked/add --data-urlencode 'domain=ads.blocked.fixture.test' >/dev/null

# Zones: one of each kept type, with records of the common types.
call zones/create --data-urlencode 'zone=fixture.test' --data-urlencode 'type=Primary' >/dev/null
add_record() {
    call zones/records/add --data-urlencode 'zone=fixture.test' "$@" >/dev/null
}
add_record --data-urlencode 'domain=www.fixture.test' --data-urlencode 'type=A' --data-urlencode 'ipAddress=192.168.50.20' --data-urlencode 'ttl=600' --data-urlencode 'comments=web server'
add_record --data-urlencode 'domain=www.fixture.test' --data-urlencode 'type=AAAA' --data-urlencode 'ipAddress=fd00::20'
add_record --data-urlencode 'domain=alias.fixture.test' --data-urlencode 'type=CNAME' --data-urlencode 'cname=www.fixture.test'
add_record --data-urlencode 'domain=fixture.test' --data-urlencode 'type=MX' --data-urlencode 'preference=10' --data-urlencode 'exchange=mail.fixture.test'
add_record --data-urlencode 'domain=fixture.test' --data-urlencode 'type=TXT' --data-urlencode 'text=v=spf1 -all'
add_record --data-urlencode 'domain=_sip._tcp.fixture.test' --data-urlencode 'type=SRV' --data-urlencode 'priority=1' --data-urlencode 'weight=2' --data-urlencode 'port=5060' --data-urlencode 'target=sip.fixture.test'
add_record --data-urlencode 'domain=disabled.fixture.test' --data-urlencode 'type=A' --data-urlencode 'ipAddress=192.168.50.21' --data-urlencode 'disable=true'
add_record --data-urlencode 'domain=expiring.fixture.test' --data-urlencode 'type=A' --data-urlencode 'ipAddress=192.168.50.22' --data-urlencode 'expiryTtl=86400'
call zones/options/set --data-urlencode 'zone=fixture.test' \
    --data-urlencode 'zoneTransfer=AllowOnlySpecifiedNameServers' \
    --data-urlencode 'zoneTransferNameServers=192.168.50.30' \
    --data-urlencode 'zoneTransferTsigKeyNames=transfer-key' \
    --data-urlencode 'notify=SpecifiedNameServers' \
    --data-urlencode 'notifyNameServers=192.168.50.30' \
    --data-urlencode 'update=AllowOnlySpecifiedIpAddresses' \
    --data-urlencode 'updateNetworkACL=192.168.50.31' \
    --data-urlencode 'queryAccess=UseSpecifiedNetworkACL' \
    --data-urlencode 'queryAccessNetworkACL=192.168.0.0/16' >/dev/null

call zones/create --data-urlencode 'zone=signed.fixture.test' --data-urlencode 'type=Primary' >/dev/null
call zones/records/add --data-urlencode 'zone=signed.fixture.test' --data-urlencode 'domain=host.signed.fixture.test' \
    --data-urlencode 'type=A' --data-urlencode 'ipAddress=192.168.50.40' >/dev/null
call zones/dnssec/sign --data-urlencode 'zone=signed.fixture.test' --data-urlencode 'algorithm=ECDSA' --data-urlencode 'curve=P256' \
    --data-urlencode 'dnsKeyTtl=3600' --data-urlencode 'zskRolloverDays=60' --data-urlencode 'nxProof=NSEC3' \
    --data-urlencode 'iterations=0' --data-urlencode 'saltLength=0' >/dev/null

call zones/create --data-urlencode 'zone=192.168.50.0/24' --data-urlencode 'type=Primary' >/dev/null
call zones/records/add --data-urlencode 'zone=50.168.192.in-addr.arpa' --data-urlencode 'domain=20.50.168.192.in-addr.arpa' \
    --data-urlencode 'type=PTR' --data-urlencode 'ptrName=www.fixture.test' >/dev/null

call zones/create --data-urlencode 'zone=forward.fixture.test' --data-urlencode 'type=Forwarder' \
    --data-urlencode 'protocol=Tcp' --data-urlencode 'forwarder=192.168.50.50' --data-urlencode 'dnssecValidation=true' \
    --data-urlencode 'proxyType=NoProxy' >/dev/null


# DHCP scope with every option the API exposes set.
call dhcp/scopes/set \
    --data-urlencode 'name=Fixture' \
    --data-urlencode 'startingAddress=192.168.50.100' \
    --data-urlencode 'endingAddress=192.168.50.199' \
    --data-urlencode 'subnetMask=255.255.255.0' \
    --data-urlencode 'leaseTimeDays=0' \
    --data-urlencode 'leaseTimeHours=12' \
    --data-urlencode 'leaseTimeMinutes=30' \
    --data-urlencode 'offerDelayTime=100' \
    --data-urlencode 'pingCheckEnabled=true' \
    --data-urlencode 'pingCheckTimeout=500' \
    --data-urlencode 'pingCheckRetries=1' \
    --data-urlencode 'domainName=fixture.test' \
    --data-urlencode 'domainSearchList=fixture.test,home' \
    --data-urlencode 'dnsUpdates=true' \
    --data-urlencode 'dnsTtl=600' \
    --data-urlencode 'serverAddress=192.168.50.1' \
    --data-urlencode 'serverHostName=boot' \
    --data-urlencode 'bootFileName=pxelinux.0' \
    --data-urlencode 'routerAddress=192.168.50.1' \
    --data-urlencode 'useThisDnsServer=false' \
    --data-urlencode 'dnsServers=192.168.50.2,192.168.50.3' \
    --data-urlencode 'winsServers=192.168.50.4' \
    --data-urlencode 'ntpServers=192.168.50.5' \
    --data-urlencode 'ntpServerDomainNames=time.fixture.test' \
    --data-urlencode 'staticRoutes=172.16.0.0|255.255.255.0|192.168.50.254' \
    --data-urlencode 'vendorInfo=MSFT 5.0|010400000002' \
    --data-urlencode 'capwapAcIpAddresses=192.168.50.6' \
    --data-urlencode 'tftpServerAddresses=192.168.50.7' \
    --data-urlencode 'genericOptions=250|74657374' \
    --data-urlencode 'exclusions=192.168.50.100|192.168.50.109' \
    --data-urlencode 'reservedLeases=printer|00-11-22-33-44-55|192.168.50.150|office printer' \
    --data-urlencode 'allowOnlyReservedLeases=false' \
    --data-urlencode 'blockLocallyAdministeredMacAddresses=true' \
    --data-urlencode 'ignoreClientIdentifierOption=true' >/dev/null

# auth.config: a user, a group, an API token, a permission change, and SSO settings.
call admin/groups/create --data-urlencode 'group=Fixture Group' --data-urlencode 'description=fixture group' >/dev/null
call admin/users/create --data-urlencode 'user=fixtureuser' --data-urlencode 'pass=fixturepass' \
    --data-urlencode 'displayName=Fixture User' >/dev/null
call admin/users/set --data-urlencode 'user=fixtureuser' --data-urlencode 'sessionTimeoutSeconds=600' \
    --data-urlencode 'memberOfGroups=Fixture Group,DNS Administrators' >/dev/null
call admin/sessions/createToken --data-urlencode 'user=fixtureuser' --data-urlencode 'tokenName=fixture-token' >/dev/null
call admin/permissions/set --data-urlencode 'section=Zones' \
    --data-urlencode 'userPermissions=fixtureuser|true|true|false' \
    --data-urlencode 'groupPermissions=Administrators|true|true|true|Fixture Group|true|false|false' >/dev/null
call admin/sso/set \
    --data-urlencode 'ssoEnabled=true' \
    --data-urlencode 'ssoAuthority=https://keycloak.fixture.test/realms/home' \
    --data-urlencode 'ssoClientId=porter' \
    --data-urlencode 'ssoClientSecret=fixture-secret' \
    --data-urlencode 'ssoAllowSignup=true' \
    --data-urlencode 'ssoAllowSignupOnlyForMappedUsers=true' \
    --data-urlencode 'ssoGroupMap=dns-admins|DNS Administrators|admins|Administrators' >/dev/null

# End the admin session so auth.config holds only the API token, whose session never expires.
# A login session would expire and drop out of the file, so a fixture holding one changes meaning
# once it ages past the session timeout.
call user/logout >/dev/null

# Stop cleanly so every pending save is flushed, then copy the config files out.
docker stop -t 30 "${NAME}" >/dev/null

rm -rf "${OUT}"
mkdir -p "${OUT}/zones" "${OUT}/scopes" "${OUT}/apps"
docker run --rm -v "${WORK}/config:/src:ro" -v "${OUT}:/out" --entrypoint /bin/sh "${IMAGE}" -c '
    set -e
    cp /src/dns.config /src/webservice.config /src/auth.config /src/log.config /out/
    cp /src/allowed.config /src/blocked.config /src/blocklist.config /out/
    cp /src/zones/*.zone /out/zones/
    cp /src/scopes/Fixture.scope /out/scopes/
    cp "/src/apps/Advanced Blocking/dnsApp.config" /out/apps/advanced-blocking.config
    chown -R '"$(id -u):$(id -g)"' /out
'

echo "Fixtures written to ${OUT}"
