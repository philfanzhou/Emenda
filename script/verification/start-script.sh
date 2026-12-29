#!/usr/bin/env bash
# No Docker daemon or deployment credentials required.
set -euo pipefail
cd "$(dirname "$0")/../.."
log=$(mktemp)
trap 'rm -f "$log"' EXIT
docker() {
    printf '%s\n' "$*" >> "$log"
    case "$1" in
        run) [[ ${!#} == --check-config && ${fail:-} != preflight ]] ;;
        ps) echo "${previous_id-previous}" ;;
        inspect) echo true ;;
        create) [[ ${fail:-} != create ]] && echo candidate ;;
        start) [[ $2 != candidate || ${fail:-} != start ]] ;;
        stop|rm|rename) return 0 ;;
        *) return 1 ;;
    esac
}
export log
export -f docker
deploy() {
    : > "$log"
    (
        unset Oss__MaintenanceMode Oss__ExpectedImageStore "${!EMENDA_@}" "${!OSS_@}" fail previous_id
        export EMENDA_DB_CONNECTION=fixture EMENDA_API_KEY=fixture OSS_INTERNAL_ENDPOINT=http://s3:8333
        export OSS_ACCESS_KEY=fixture OSS_SECRET_KEY=fixture OSS_PUBLIC_BASE_URL=https://example.invalid
        if (( $# )); then export "$@"; fi
        bash -c '[[ $(type -t docker) == function ]] || exit 2; source start.sh'
    )
}
reject() {
    if deploy "$@" 2>/dev/null; then echo "Unexpected deployment success" >&2; exit 1; fi
    if grep -Eq '^(stop|rename|rm|start) previous' "$log"; then echo "Old container touched" >&2; exit 1; fi
}
upstreams=(EMENDA_TUTOR_BASE_URL=https://tutor.invalid EMENDA_TUTOR_API_KEY=tutor-key
           EMENDA_LAYOUT_BASE_URL=https://layout.invalid EMENDA_LAYOUT_API_KEY=layout-key)
deploy EMENDA_EXTRACTION_CLEANUP_LEGACY_OBJECTS=true
if grep -q 'CleanupLegacyObjects' "$log"; then exit 1; fi
reject EMENDA_TUTOR_API_KEY=partial
reject EMENDA_LAYOUT_BASE_URL=https://layout.invalid
reject EMENDA_STUDENT_ASSERTION_AUDIENCE=partial
reject EMENDA_STUDENT_ASSERTION_ISSUER=test EMENDA_STUDENT_ASSERTION_AUDIENCE=test EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE=/missing/file
reject EMENDA_ADMIN_CLIENT_ID=partial
reject EMENDA_MCP_PORTAL_URL=https://portal.invalid
gateway=(EMENDA_MCP_GATEWAY_ONLY=true EMENDA_STUDENT_ASSERTION_ISSUER=test
    EMENDA_STUDENT_ASSERTION_AUDIENCE=test EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE=README.md)
reject EMENDA_MCP_GATEWAY_ONLY=true
reject "${gateway[@]}" EMENDA_MCP_PRIVATE_BIND=0.0.0.0
reject "${gateway[@]}" EMENDA_EXTRA_HTTP_PORTS=5010
reject "${gateway[@]}" EMENDA_MCP_PORTAL_URL=https://portal.invalid EMENDA_MCP_PUBLIC_ORIGIN=https://mcp.invalid
deploy "${gateway[@]}"
grep -q '127.0.0.1:5007:5007' "$log"
grep -q 'Emenda__Mcp__GatewayOnly=true' "$log"
deploy EMENDA_MCP_PORTAL_URL=https://portal.invalid EMENDA_MCP_PUBLIC_ORIGIN=https://mcp.invalid
grep -q 'Emenda__Mcp__Portal__Caller=platform' "$log"
reject EMENDA_SHARED_ORIGINALS_STUDENTS=student
reject "${upstreams[@]}" EMENDA_LAYOUT_ENABLED=false
reject "${upstreams[@]}" EMENDA_EXTRACTION_ENABLED=false
reject EMENDA_SHARED_ORIGINALS_ENABLED=false EMENDA_SHARED_ORIGINALS_STUDENTS=student
reject OSS_INTERNAL_ENDPOINT=s3:8333 OSS_INTERNAL_SECURE=true
reject OSS_INTERNAL_ENDPOINT=ftp://s3:8333
reject fail=preflight
reject fail=create
deploy EMENDA_ADMIN_AUTHORITY=http://identity.local EMENDA_ADMIN_CLIENT_ID=fixture \
    EMENDA_ADMIN_CLIENT_SECRET=fixture EMENDA_ADMIN_REDIRECT_URI=http://console.local:5007/admin/auth/oidc/callback \
    EMENDA_ADMIN_OIDC_PROVIDER=Standard EMENDA_ADMIN_OIDC_ROLE_CLAIM=roles
if grep -q 'Emenda__Admin__Oidc__Provider' "$log"; then exit 1; fi
grep -q '^run .*Emenda__Admin__Oidc__Authority=http://identity.local ' "$log"
grep -q '^create .*Emenda__Admin__Oidc__RoleClaim=roles ' "$log"
grep -q '^create .*Emenda__Admin__Oidc__RedirectUri=http://console.local:5007/admin/auth/oidc/callback ' "$log"
deploy previous_id= EMENDA_LOG_MAX_SIZE=99m EMENDA_LOG_MAX_FILE=8
grep -q '^create .*--log-opt max-size=20m --log-opt max-file=3 ' "$log"
grep -q '^create .*Oss__InternalEndpoint=http://s3:8333 ' "$log"
if grep -Eq 'Oss__(MaintenanceMode|ExpectedImageStore)=' "$log"; then exit 1; fi
deploy previous_id= Oss__MaintenanceMode=true Oss__ExpectedImageStore=http://s3:8333/emenda
grep -q '^run .*Oss__MaintenanceMode=true .*Oss__ExpectedImageStore=http://s3:8333/emenda ' "$log"
grep -q '^create .*Oss__MaintenanceMode=true .*Oss__ExpectedImageStore=http://s3:8333/emenda ' "$log"
deploy previous_id= OSS_INTERNAL_ENDPOINT=https://s3:443 OSS_INTERNAL_SECURE=false
grep -q '^run .*Oss__InternalEndpoint=https://s3:443 ' "$log"
grep -q '^create .*Oss__InternalEndpoint=https://s3:443 ' "$log"
if grep -q 'Oss__InternalSecure' "$log"; then exit 1; fi
if grep -Eq '^(stop|inspect|rm) ' "$log"; then exit 1; fi
shared=(EMENDA_SHARED_ORIGINALS_STUDENT_URL=https://student.invalid
        EMENDA_SHARED_ORIGINALS_KEY_ID=fixture EMENDA_SHARED_ORIGINALS_KEY_FILE="$PWD/start.sh")
deploy "${shared[@]}" EMENDA_SHARED_ORIGINALS_STUDENTS="one two"
grep -q 'EnabledStudents__0=one .*EnabledStudents__1=two' "$log"
deploy "${shared[@]}"
grep -q 'SharedOriginals__StudentBaseUrl=https://student.invalid' "$log"
if grep -q 'EnabledStudents' "$log"; then exit 1; fi
deploy EMENDA_EXTRACTION_ENABLED=false EMENDA_LAYOUT_ENABLED=false
if grep -Eq 'TutorBaseUrl|Layout__BaseUrl|__Enabled=|PostLogoutRedirectUri|DynamicCallers__Path' "$log"; then exit 1; fi
deploy "${upstreams[@]}" EMENDA_EXTRA_HTTP_PORTS="5010 5011" EMENDA_ADMIN_POST_LOGOUT_REDIRECT_URI=obsolete EMENDA_EXTRACTION_CLEANUP_LEGACY_OBJECTS=true
grep -q '^run .*Emenda__Security__DynamicCallers__CheckDatabase=true .*--check-config$' "$log"
if grep -Eq '__Enabled=|PostLogoutRedirectUri|AutoOrientPages|CleanupLegacyObjects' "$log"; then exit 1; fi
grep -q '^create .*5010:5007 .*5011:5007 .*Emenda__Extraction__TutorApiKey=tutor-key .*Mistake__Layout__ApiKey=layout-key' "$log"
[[ $(cut -d' ' -f1 "$log" | paste -sd' ' -) == "run ps create inspect stop rename rename start rm" ]]
if deploy fail=start; then exit 1; fi
grep -q '^rename previous emenda$' "$log"
grep -q '^start previous$' "$log"
echo "Deployment script checks passed."
