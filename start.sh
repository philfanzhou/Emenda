#!/bin/bash
# Emenda deployment entry point.
#
# The product reads standard appsettings/environment configuration only and
# owns a dedicated PostgreSQL database and S3 bucket. Callers authenticate with
# a per-caller credential header (X-Emenda-Api-Key).
set -e

IMAGE_NAME="${EMENDA_IMAGE:-emenda:latest}"
CONTAINER_NAME="${EMENDA_CONTAINER_NAME:-emenda}"
PORT="${EMENDA_HTTP_PORT:-5007}"
DATA_MOUNT="${EMENDA_DATA_DIR:-emenda-data}:/app/data"

if [ "${1:-}" = "--init-callers" ]; then
    # Exclusive creation only. Reinitializing lost state is an operator action,
    # never an automatic response to a missing credential volume.
    docker run --rm --entrypoint /bin/sh -v "$DATA_MOUNT" "$IMAGE_NAME" -c \
      'umask 077; set -C; printf '\''{"version":1,"callers":[]}\n'\'' > /app/data/emenda-callers.json'
    echo "Initialized caller store. Use this only for the first PostgreSQL import."
    exit 0
fi
if [ "$#" -ne 0 ]; then
    echo "Usage: $0 [--init-callers]" >&2
    exit 2
fi

require_env() {
    local name="$1"
    if [ -z "${!name:-}" ]; then
        echo "Error: $name is required." >&2
        exit 1
    fi
}

require_env EMENDA_DB_CONNECTION
require_env EMENDA_API_KEY
require_env OSS_INTERNAL_ENDPOINT
require_env OSS_ACCESS_KEY
require_env OSS_SECRET_KEY
require_env OSS_PUBLIC_BASE_URL

if [[ ! $OSS_INTERNAL_ENDPOINT =~ ^[Hh][Tt][Tt][Pp][Ss]?://[^/]+/?$ ]]; then
    echo "Error: OSS_INTERNAL_ENDPOINT must be an http:// or https:// origin with an optional port." >&2
    exit 1
fi
OSS_BUCKET_NAME="${OSS_BUCKET_NAME:-emenda}"

# Shared Student originals are opt-in. Keep the mount/endpoint when disabling new intake
# so existing job holds can still be read and released. Validate before replacing a container.
shared_originals=()
# A stale off switch plus a retained list must not silently enroll students.
if [[ -n ${EMENDA_SHARED_ORIGINALS_STUDENTS:-} && ${EMENDA_SHARED_ORIGINALS_ENABLED:-true} != true ]]; then
    echo "Remove obsolete EMENDA_SHARED_ORIGINALS_ENABLED. Clear EMENDA_SHARED_ORIGINALS_STUDENTS to stop new enrollment." >&2
    exit 1
fi
if [[ -n ${EMENDA_SHARED_ORIGINALS_STUDENTS:-}${EMENDA_SHARED_ORIGINALS_STUDENT_URL:-}${EMENDA_SHARED_ORIGINALS_KEY_FILE:-}${EMENDA_SHARED_ORIGINALS_KEY_ID:-} ]]; then
    require_env EMENDA_SHARED_ORIGINALS_STUDENT_URL
    require_env EMENDA_SHARED_ORIGINALS_KEY_ID
    require_env EMENDA_SHARED_ORIGINALS_KEY_FILE
    if [[ $EMENDA_SHARED_ORIGINALS_KEY_FILE != /* || ! -f $EMENDA_SHARED_ORIGINALS_KEY_FILE ]]; then
        printf '%s\n' 'EMENDA_SHARED_ORIGINALS_KEY_FILE must name an absolute regular file.' >&2; exit 1
    fi
    shared_originals+=(-v "${EMENDA_SHARED_ORIGINALS_KEY_FILE}:/run/secrets/emenda-originals.pem:ro"
        -e "Emenda__SharedOriginals__StudentBaseUrl=${EMENDA_SHARED_ORIGINALS_STUDENT_URL}"
        -e "Emenda__SharedOriginals__EmendaKeyPath=/run/secrets/emenda-originals.pem"
        -e "Emenda__SharedOriginals__EmendaKeyId=${EMENDA_SHARED_ORIGINALS_KEY_ID}")
    if [[ -n ${EMENDA_SHARED_ORIGINALS_STUDENTS:-} ]]; then
        read -ra students <<< "$EMENDA_SHARED_ORIGINALS_STUDENTS"
        [[ ${#students[@]} -gt 0 ]] || { printf '%s\n' 'Missing shared-original student allowlist.' >&2; exit 1; }
        for i in "${!students[@]}"; do
            [[ ${students[i]} =~ ^[a-zA-Z0-9][a-zA-Z0-9_-]{0,35}$ ]] || { printf '%s\n' 'Invalid shared-original student ID.' >&2; exit 1; }
            shared_originals+=(-e "Emenda__SharedOriginals__EnabledStudents__${i}=${students[i]}")
        done
    fi
fi

# Each integration needs either a complete set of inputs or none.
optional=()
if [[ -n ${EMENDA_TUTOR_BASE_URL:-}${EMENDA_TUTOR_API_KEY:-}${EMENDA_LAYOUT_BASE_URL:-}${EMENDA_LAYOUT_API_KEY:-} ]]; then
    for old in EMENDA_EXTRACTION_ENABLED EMENDA_LAYOUT_ENABLED; do
        if [[ ${!old:-true} != true ]]; then
            echo "Remove obsolete $old. Clear both Tutor and layout credentials to keep extraction unavailable." >&2
            exit 1
        fi
    done
    require_env EMENDA_TUTOR_BASE_URL
    require_env EMENDA_TUTOR_API_KEY
    require_env EMENDA_LAYOUT_BASE_URL
    require_env EMENDA_LAYOUT_API_KEY
    optional+=(-e "Emenda__Extraction__TutorBaseUrl=$EMENDA_TUTOR_BASE_URL"
               -e "Emenda__Extraction__TutorApiKey=$EMENDA_TUTOR_API_KEY"
               -e "Mistake__Layout__BaseUrl=$EMENDA_LAYOUT_BASE_URL"
               -e "Mistake__Layout__ApiKey=$EMENDA_LAYOUT_API_KEY")
fi
if [[ -n ${EMENDA_LAYOUT_PER_IMAGE_BUDGET_SECONDS:-} ]]; then
    require_env EMENDA_LAYOUT_BASE_URL
    optional+=(-e "Mistake__Layout__PerImageBudgetSeconds=$EMENDA_LAYOUT_PER_IMAGE_BUDGET_SECONDS")
fi
if [[ -n ${EMENDA_ADMIN_AUTHORITY:-}${EMENDA_ADMIN_CLIENT_ID:-}${EMENDA_ADMIN_CLIENT_SECRET:-}${EMENDA_ADMIN_REDIRECT_URI:-} ]]; then
    require_env EMENDA_ADMIN_AUTHORITY
    require_env EMENDA_ADMIN_CLIENT_ID
    require_env EMENDA_ADMIN_CLIENT_SECRET
    require_env EMENDA_ADMIN_REDIRECT_URI
fi
if [[ -n ${EMENDA_STUDIA_BASE_URL:-}${EMENDA_STUDIA_ADMIN_DIRECTORY_KEY:-} ]]; then
    require_env EMENDA_STUDIA_BASE_URL
    require_env EMENDA_STUDIA_ADMIN_DIRECTORY_KEY
fi
case "${EMENDA_MCP_GATEWAY_ONLY:-false}" in
    true)
        require_env EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE
        if [[ ! $PORT =~ ^[0-9]+$ || -n ${EMENDA_EXTRA_HTTP_PORTS:-} ]]; then
            echo "Gateway mode requires one numeric port." >&2
            exit 1
        fi
        bind=${EMENDA_MCP_PRIVATE_BIND:-127.0.0.1}
        if [[ ! $bind =~ ^(127|10|192[.]168|172[.](1[6-9]|2[0-9]|3[01]))[.] ]] ||
           [[ ! $bind =~ ^[0-9]+[.][0-9]+[.][0-9]+[.][0-9]+$ ]]; then
            echo "Gateway mode requires a loopback or private IPv4 address." >&2
            exit 1
        fi
        PORT="$bind:$PORT"
        if [[ -n ${EMENDA_MCP_PORTAL_URL:-}${EMENDA_MCP_PUBLIC_ORIGIN:-} ]]; then
            echo "Gateway mode excludes standalone pairing." >&2
            exit 1
        fi
        optional+=(-e Emenda__Mcp__GatewayOnly=true) ;;
    false) ;;
    *) echo "Invalid EMENDA_MCP_GATEWAY_ONLY" >&2; exit 1 ;;
esac
if [[ -n ${EMENDA_MCP_PORTAL_URL:-}${EMENDA_MCP_PUBLIC_ORIGIN:-} ]]; then
    require_env EMENDA_MCP_PORTAL_URL
    require_env EMENDA_MCP_PUBLIC_ORIGIN
    optional+=(-e "Emenda__Mcp__Portal__BaseUrl=$EMENDA_MCP_PORTAL_URL"
               -e "Emenda__Mcp__Portal__PublicOrigin=$EMENDA_MCP_PUBLIC_ORIGIN"
               -e "Emenda__Mcp__Portal__Caller=${EMENDA_CALLER_NAME:-platform}")
fi
if [[ -n ${EMENDA_STUDENT_ASSERTION_ISSUER:-}${EMENDA_STUDENT_ASSERTION_AUDIENCE:-}${EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE:-}${EMENDA_STUDENT_ASSERTION_CALLER:-} ]]; then
    require_env EMENDA_STUDENT_ASSERTION_ISSUER
    require_env EMENDA_STUDENT_ASSERTION_AUDIENCE
    require_env EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE
    if [ ! -f "$EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE" ]; then
        echo "Error: EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE is not a file." >&2
        exit 1
    fi
    assertion_pem=$(cat "$EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE")
    require_env assertion_pem
    optional+=(-e "Emenda__Security__PortalStudentAssertions__0__CallerName=${EMENDA_STUDENT_ASSERTION_CALLER:-${EMENDA_CALLER_NAME:-platform}}"
               -e "Emenda__Security__PortalStudentAssertions__0__Issuer=${EMENDA_STUDENT_ASSERTION_ISSUER}"
               -e "Emenda__Security__PortalStudentAssertions__0__Audience=${EMENDA_STUDENT_ASSERTION_AUDIENCE}"
               -e "Emenda__Security__PortalStudentAssertions__0__PublicKeyPem=$assertion_pem")
fi
# Behind a reverse proxy that sets X-Forwarded-*.
[ -n "${EMENDA_FORWARDED_HEADERS:-}" ] && optional+=(-e "ASPNETCORE_FORWARDEDHEADERS_ENABLED=${EMENDA_FORWARDED_HEADERS}")
# Docker validates published ports during create, including address-qualified mappings.
ports=(-p "$PORT:5007")
read -ra extra_ports <<< "${EMENDA_EXTRA_HTTP_PORTS:-}"
for port in "${extra_ports[@]}"; do ports+=(-p "$port:5007"); done

if [[ -v Oss__MaintenanceMode ]]; then
    optional+=(-e Oss__MaintenanceMode="$Oss__MaintenanceMode")
fi
if [[ -v Oss__ExpectedImageStore ]]; then
    optional+=(-e Oss__ExpectedImageStore="$Oss__ExpectedImageStore")
fi

runtime=(
  -v "$DATA_MOUNT"
  -e TZ="${TZ:-Asia/Shanghai}"
  -e ConnectionStrings__Emenda="${EMENDA_DB_CONNECTION}"
  -e Emenda__Admin__StudentDirectory__BaseUrl="${EMENDA_STUDIA_BASE_URL:-}"
  -e Emenda__Admin__StudentDirectory__ApiKey="${EMENDA_STUDIA_ADMIN_DIRECTORY_KEY:-}"
  -e Emenda__Admin__RequiredRole="${EMENDA_ADMIN_REQUIRED_ROLE:-admin}"
  -e Emenda__Admin__Oidc__Authority="${EMENDA_ADMIN_AUTHORITY:-}"
  -e Emenda__Admin__Oidc__RoleClaim="${EMENDA_ADMIN_OIDC_ROLE_CLAIM:-role}"
  -e Emenda__Admin__Oidc__ClientId="${EMENDA_ADMIN_CLIENT_ID:-}"
  -e Emenda__Admin__Oidc__ClientSecret="${EMENDA_ADMIN_CLIENT_SECRET:-}"
  -e Emenda__Admin__Oidc__RedirectUri="${EMENDA_ADMIN_REDIRECT_URI:-}"
  -e Emenda__Security__Callers__0__Name="${EMENDA_CALLER_NAME:-platform}"
  -e Emenda__Security__Callers__0__ApiKey="${EMENDA_API_KEY}"
  -e Oss__InternalEndpoint="${OSS_INTERNAL_ENDPOINT}"
  -e Oss__AccessKey="${OSS_ACCESS_KEY}"
  -e Oss__SecretKey="${OSS_SECRET_KEY}"
  -e Oss__LegacyImageBucket="${OSS_LEGACY_IMAGE_BUCKET:-}"
  -e Oss__BucketName="${OSS_BUCKET_NAME}"
  -e Oss__PublicBaseUrl="${OSS_PUBLIC_BASE_URL}"
  "${shared_originals[@]}" "${optional[@]}"
)

# Use the exact same inputs as the server. The image supplies the caller file path.
if ! docker run --rm -e Emenda__Security__DynamicCallers__CheckDatabase=true "${runtime[@]}" "$IMAGE_NAME" --check-config; then
    echo "Configuration check failed. Use --init-callers only for a new installation. Check connectivity and restore the full database including emenda_security." >&2
    exit 1
fi

# Let Docker validate the container options before taking the existing instance down.
if [[ ! $CONTAINER_NAME =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]+$ ]]; then
    echo "Invalid container name." >&2
    exit 1
fi
previous=$(docker ps -aq --filter "name=^/${CONTAINER_NAME//./[.]}$")
candidate=$(docker create --restart unless-stopped \
    --log-opt max-size=20m \
    --log-opt max-file=3 \
    "${ports[@]}" "${runtime[@]}" "$IMAGE_NAME")
trap 'docker rm "$candidate" >/dev/null 2>&1 || true' EXIT
if [[ -n $previous ]]; then
    was_running=$(docker inspect --format '{{.State.Running}}' "$previous")
    if [[ $was_running == true ]]; then docker stop "$previous"; fi
    if ! docker rename "$previous" "${CONTAINER_NAME}-old-$previous"; then
        if [[ $was_running == true ]]; then docker start "$previous"; fi
        exit 1
    fi
fi
if ! docker rename "$candidate" "$CONTAINER_NAME" || ! docker start "$candidate"; then
    docker rm "$candidate"
    trap - EXIT
    if [[ -n $previous ]]; then
        docker rename "$previous" "$CONTAINER_NAME"
        if [[ $was_running == true ]]; then docker start "$previous"; fi
    fi
    exit 1
fi
trap - EXIT
if [[ -n $previous ]]; then docker rm "$previous"; fi
