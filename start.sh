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
    echo "Initialized caller store. Preserve this volume; initialization does not restore historical revocations."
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

OSS_INTERNAL_SECURE="${OSS_INTERNAL_SECURE:-false}"
OSS_SECRET_KEY="${OSS_SECRET_KEY}"
OSS_BUCKET_NAME="${OSS_BUCKET_NAME:-emenda}"

# Shared Student originals are opt-in. Keep the mount/endpoint when disabling new intake
# so existing job holds can still be read and released. Validate before replacing a container.
shared_originals=()
case "${EMENDA_SHARED_ORIGINALS_ENABLED:-false}" in
    true|false) ;;
    *) printf '%s\n' 'Invalid EMENDA_SHARED_ORIGINALS_ENABLED (expected true or false).' >&2; exit 1 ;;
esac
if [[ ${EMENDA_SHARED_ORIGINALS_ENABLED:-false} == true || -n ${EMENDA_SHARED_ORIGINALS_STUDENT_URL:-}${EMENDA_SHARED_ORIGINALS_KEY_FILE:-}${EMENDA_SHARED_ORIGINALS_KEY_ID:-} ]]; then
    require_env EMENDA_SHARED_ORIGINALS_STUDENT_URL
    require_env EMENDA_SHARED_ORIGINALS_KEY_ID
    require_env EMENDA_SHARED_ORIGINALS_KEY_FILE
    if [[ $EMENDA_SHARED_ORIGINALS_KEY_FILE != /* || ! -f $EMENDA_SHARED_ORIGINALS_KEY_FILE ]]; then
        printf '%s\n' 'EMENDA_SHARED_ORIGINALS_KEY_FILE must name an absolute regular file.' >&2; exit 1
    fi
    shared_originals+=(-v "${EMENDA_SHARED_ORIGINALS_KEY_FILE}:/run/secrets/emenda-originals.pem:ro"
        -e "Emenda__SharedOriginals__Enabled=${EMENDA_SHARED_ORIGINALS_ENABLED:-false}"
        -e "Emenda__SharedOriginals__StudentBaseUrl=${EMENDA_SHARED_ORIGINALS_STUDENT_URL}"
        -e "Emenda__SharedOriginals__EmendaKeyPath=/run/secrets/emenda-originals.pem"
        -e "Emenda__SharedOriginals__EmendaKeyId=${EMENDA_SHARED_ORIGINALS_KEY_ID}")
    if [[ ${EMENDA_SHARED_ORIGINALS_ENABLED:-false} == true ]]; then
        require_env EMENDA_SHARED_ORIGINALS_STUDENTS
        read -ra students <<< "$EMENDA_SHARED_ORIGINALS_STUDENTS"
        [[ ${#students[@]} -gt 0 ]] || { printf '%s\n' 'Missing shared-original student allowlist.' >&2; exit 1; }
        for i in "${!students[@]}"; do
            [[ ${students[i]} =~ ^[a-zA-Z0-9][a-zA-Z0-9_-]{0,35}$ ]] || { printf '%s\n' 'Invalid shared-original student ID.' >&2; exit 1; }
            shared_originals+=(-e "Emenda__SharedOriginals__EnabledStudents__${i}=${students[i]}")
        done
    fi
fi

if ! docker run --rm --entrypoint /bin/sh -v "$DATA_MOUNT" "$IMAGE_NAME" \
    -c 'test -s /app/data/emenda-callers.json'; then
    echo "Caller store is missing or empty. For a new installation, run $0 --init-callers explicitly; restore lost state instead of reinitializing it." >&2
    exit 1
fi

if [ -n "$(docker ps -q --filter "name=^/${CONTAINER_NAME}$")" ]; then
    echo "Container is already running, stopping it..."
    docker stop "$CONTAINER_NAME"
fi
if [ -n "$(docker ps -aq --filter "name=^/${CONTAINER_NAME}$")" ]; then
    echo "Removing old container..."
    docker rm "$CONTAINER_NAME"
fi

# Optional capabilities. Each is off unless its switch is set, and then requires its own settings.
optional=()
require_all() {
    local feature="$1"; shift
    for name in "$@"; do
        if [ -z "${!name:-}" ]; then
            echo "Error: $name is required when $feature is enabled." >&2
            exit 1
        fi
    done
}
# Worksheet extraction (AI Tutor recognition).
if [ -n "${EMENDA_EXTRACTION_ENABLED:-}" ]; then
    require_all EMENDA_EXTRACTION_ENABLED EMENDA_TUTOR_BASE_URL EMENDA_TUTOR_API_KEY
    optional+=(-e "Emenda__Extraction__Enabled=${EMENDA_EXTRACTION_ENABLED}"
                -e "Emenda__Extraction__TutorBaseUrl=${EMENDA_TUTOR_BASE_URL}"
                -e "Emenda__Extraction__TutorApiKey=${EMENDA_TUTOR_API_KEY}")
    [ -n "${EMENDA_EXTRACTION_AUTO_ORIENT_PAGES:-}" ] &&
        optional+=(-e "Emenda__Extraction__AutoOrientPages=${EMENDA_EXTRACTION_AUTO_ORIENT_PAGES}")
    [ -n "${EMENDA_EXTRACTION_CLEANUP_LEGACY_OBJECTS:-}" ] &&
        optional+=(-e "Emenda__Extraction__CleanupLegacyObjects=${EMENDA_EXTRACTION_CLEANUP_LEGACY_OBJECTS}")
fi
# StructaDoc layout detection for automatic crops.
if [ -n "${EMENDA_LAYOUT_ENABLED:-}" ]; then
    require_all EMENDA_LAYOUT_ENABLED EMENDA_LAYOUT_BASE_URL EMENDA_LAYOUT_API_KEY
    optional+=(-e "Mistake__Layout__Enabled=${EMENDA_LAYOUT_ENABLED}"
               -e "Mistake__Layout__BaseUrl=${EMENDA_LAYOUT_BASE_URL}"
               -e "Mistake__Layout__ApiKey=${EMENDA_LAYOUT_API_KEY}")
    [ -n "${EMENDA_LAYOUT_PER_IMAGE_BUDGET_SECONDS:-}" ] &&
        optional+=(-e "Mistake__Layout__PerImageBudgetSeconds=${EMENDA_LAYOUT_PER_IMAGE_BUDGET_SECONDS}")
fi
# Signed student assertions from the Portal, verified with the Portal's public key (a PEM file).
if [ -n "${EMENDA_STUDENT_ASSERTION_ISSUER:-}" ]; then
    require_all EMENDA_STUDENT_ASSERTION_ISSUER EMENDA_STUDENT_ASSERTION_AUDIENCE EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE
    if [ ! -f "$EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE" ]; then
        echo "Error: EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE is not a file." >&2
        exit 1
    fi
    optional+=(-e "Emenda__Security__PortalStudentAssertions__0__CallerName=${EMENDA_STUDENT_ASSERTION_CALLER:-${EMENDA_CALLER_NAME:-platform}}"
               -e "Emenda__Security__PortalStudentAssertions__0__Issuer=${EMENDA_STUDENT_ASSERTION_ISSUER}"
               -e "Emenda__Security__PortalStudentAssertions__0__Audience=${EMENDA_STUDENT_ASSERTION_AUDIENCE}"
               -e "Emenda__Security__PortalStudentAssertions__0__PublicKeyPem=$(cat "$EMENDA_STUDENT_ASSERTION_PUBLIC_KEY_FILE")")
fi
# Behind a reverse proxy that sets X-Forwarded-*.
[ -n "${EMENDA_FORWARDED_HEADERS:-}" ] && optional+=(-e "ASPNETCORE_FORWARDEDHEADERS_ENABLED=${EMENDA_FORWARDED_HEADERS}")
# Additional host ports for the same listener, space separated.
for extra in ${EMENDA_EXTRA_HTTP_PORTS:-}; do optional+=(-p "${extra}:5007"); done

docker run -d \
  --name "$CONTAINER_NAME" \
  --restart unless-stopped \
  --log-opt max-size="${EMENDA_LOG_MAX_SIZE:-20m}" \
  --log-opt max-file="${EMENDA_LOG_MAX_FILE:-3}" \
  -p "${PORT}:5007" \
  -v "$DATA_MOUNT" \
  -e TZ="${TZ:-Asia/Shanghai}" \
  -e ConnectionStrings__Emenda="${EMENDA_DB_CONNECTION}" \
  -e Emenda__Security__DynamicCallers__Path="/app/data/emenda-callers.json" \
  -e Emenda__Admin__StudentDirectory__BaseUrl="${EMENDA_STUDIA_BASE_URL:-}" \
  -e Emenda__Admin__StudentDirectory__ApiKey="${EMENDA_STUDIA_ADMIN_DIRECTORY_KEY:-}" \
  -e Emenda__Admin__RequiredRole="${EMENDA_ADMIN_REQUIRED_ROLE:-admin}" \
  -e Emenda__Admin__Oidc__Authority="${EMENDA_ADMIN_AUTHORITY:-}" \
  -e Emenda__Admin__Oidc__Provider="${EMENDA_ADMIN_OIDC_PROVIDER:-}" \
  -e Emenda__Admin__Oidc__RoleClaim="${EMENDA_ADMIN_OIDC_ROLE_CLAIM:-role}" \
  -e Emenda__Admin__Oidc__ClientId="${EMENDA_ADMIN_CLIENT_ID:-}" \
  -e Emenda__Admin__Oidc__ClientSecret="${EMENDA_ADMIN_CLIENT_SECRET:-}" \
  -e Emenda__Admin__Oidc__RedirectUri="${EMENDA_ADMIN_REDIRECT_URI:-}" \
  -e Emenda__Admin__Oidc__PostLogoutRedirectUri="${EMENDA_ADMIN_POST_LOGOUT_REDIRECT_URI:-}" \
  -e Emenda__Security__Callers__0__Name="${EMENDA_CALLER_NAME:-platform}" \
  -e Emenda__Security__Callers__0__ApiKey="${EMENDA_API_KEY}" \
  -e Oss__InternalEndpoint="${OSS_INTERNAL_ENDPOINT}" \
  -e Oss__InternalSecure="${OSS_INTERNAL_SECURE}" \
  -e Oss__AccessKey="${OSS_ACCESS_KEY}" \
  -e Oss__SecretKey="${OSS_SECRET_KEY}" \
  -e Oss__LegacyImageBucket="${OSS_LEGACY_IMAGE_BUCKET:-}" \
  -e Oss__BucketName="${OSS_BUCKET_NAME}" \
  -e Oss__PublicBaseUrl="${OSS_PUBLIC_BASE_URL}" \
  "${shared_originals[@]}" "${optional[@]}" \
  "$IMAGE_NAME"
