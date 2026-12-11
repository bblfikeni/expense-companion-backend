"""Run the root Makefile's scoped deployment, health and cleanup commands."""

import ipaddress
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[1]
REQUIRED_ENV = {
    "api": {
        "ConnectionStrings__CompanionDb": "COMPANION_API_DB",
        "RabbitMq__ConnectionString": "COMPANION_API_RABBITMQ",
        "Auth__Jwt__SigningKey": "COMPANION_JWT_SIGNING_KEY",
        "Auth__Otps__Pepper": "COMPANION_OTP_PEPPER",
        "Cors__AllowedOrigins": "COMPANION_WEB_ORIGIN",
    },
    "extraction": {
        "ConnectionStrings__ExtractionDb": "COMPANION_EXTRACTION_DB",
        "RabbitMq__ConnectionString": "COMPANION_EXTRACTION_RABBITMQ",
    },
    "notification": {
        "RabbitMq__ConnectionString": "COMPANION_NOTIFICATION_RABBITMQ",
        "Resend__ApiKey": "COMPANION_RESEND_API_KEY",
        "Resend__From": "COMPANION_RESEND_FROM",
    },
}
ENDPOINTS = {"api": "/health", "web": "/", "realtime": "/health"}
RABBIT_PROBES = {
    "api": "Api",
    "extraction": "Extraction",
    "notification": "Notification",
}


class OpsError(Exception):
    pass


def seconds(name):
    value = os.environ[name]
    if not value.isdecimal() or int(value) < 1:
        raise OpsError(f"Set {name} to a positive number of seconds.")
    return int(value)


def capture(command, description, timeout=None, deadline=None):
    if deadline is not None:
        timeout = min(timeout, deadline - time.monotonic())
        if timeout <= 0:
            raise OpsError("Deployment readiness deadline expired.")
    try:
        result = subprocess.run(command, capture_output=True, text=True, timeout=timeout)
    except subprocess.TimeoutExpired:
        raise OpsError(f"{description} timed out after {timeout:.2g}s.") from None
    except FileNotFoundError:
        raise OpsError(f"Install or configure {command[0]}.") from None
    if result.returncode:
        raise OpsError(f"{description} failed (exit {result.returncode}).")
    return result.stdout.strip()


def model(compose, timeout=None):
    return json.loads(capture(
        [*compose, "config", "--format", "json"],
        "Compose configuration validation. Check Docker Compose, DEPLOY_ENV and deployment settings",
        timeout,
    ))["services"]


def check_secret_path(path, setting):
    # Validate both the original checkout location and any symlink target.
    for candidate in (Path(os.path.abspath(path)), Path(path).resolve()):
        try:
            relative = candidate.relative_to(ROOT)
        except ValueError:
            continue
        if relative.parts and relative.parts[0] == "secrets":
            continue
        if relative.parent == Path(".") and (relative.name == ".env" or relative.name.startswith(".env.")):
            continue
        raise OpsError(f"{setting}: keep this file outside the checkout or in an excluded location under secrets/ or .env.* at the root.")


def check_settings(service, config):
    env = config.get("environment", {})
    required = REQUIRED_ENV.get(service, {})
    missing = [variable for key, variable in required.items() if not env.get(key, "").strip()]
    if service in RABBIT_PROBES and env.get("RabbitMq__RequiredVirtualHost", "").strip() in {"", "/", "bot", "prod"}:
        raise OpsError("Set COMPANION_RABBITMQ_VHOST to the provisioned Companion-only virtual host.")
    if service == "web" and not config["build"]["args"]["VITE_COMPANION_API_URL"].strip():
        missing.append("COMPANION_WEB_API_URL")
    if missing:
        raise OpsError(f"{service}: set {', '.join(missing)} in DEPLOY_ENV or the environment.")
    if service == "web" and not is_valid_public_origin(config["build"]["args"].get("VITE_PUBLIC_ORIGIN", "")):
        raise OpsError(
            "web: set COMPANION_PUBLIC_ORIGIN to an absolute HTTPS origin without credentials, path, query or fragment."
        )


def is_valid_public_origin(value):
    if not value or value != value.strip() or any(character.isspace() for character in value):
        return False
    try:
        address = urlsplit(value)
        if (
            address.scheme != "https"
            or not address.netloc
            or address.username is not None
            or address.password is not None
            or address.path not in {"", "/"}
            or address.query
            or address.fragment
            or "?" in value
            or "#" in value
        ):
            return False
        address.port
        hostname = address.hostname
        if not hostname or "%" in hostname or "\\" in hostname:
            return False
        try:
            ipaddress.ip_address(hostname)
        except ValueError:
            labels = hostname.rstrip(".").split(".")
            if not labels or all(label.isdecimal() for label in labels):
                return False
            ascii_labels = hostname.rstrip(".").encode("idna").decode("ascii").split(".")
            if any(not re.fullmatch(r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?", label) for label in ascii_labels):
                return False
    except (UnicodeError, ValueError):
        return False
    return True


def check_health(compose, service, config, timeout, deadline=None):
    name = f"companion-{service}"
    running = capture([*compose, "ps", "--status", "running", "--services", name],
                      f"{service} container status check", timeout, deadline)
    if name not in running.splitlines():
        raise OpsError(f"{service}: no running container in this Compose project.")

    if service in ENDPOINTS:
        port = config["ports"][0]["published"]
        url = os.environ.get(f"COMPANION_{service.upper()}_HEALTH_URL") or f"http://127.0.0.1:{port}{ENDPOINTS[service]}"
        try:
            address = urlsplit(url)
            if address.scheme not in {"http", "https"} or not address.hostname or address.username is not None or address.query or address.fragment:
                raise ValueError
        except ValueError:
            raise OpsError(f"{service}: use a plain HTTP(S) health URL without credentials, query or fragment.") from None
        status = capture(["curl", "--disable", "--silent", "--output", os.devnull, "--write-out", "%{http_code}",
                          "--max-time", str(timeout), "--", url], f"{service} HTTP check", timeout, deadline)
        if not status.startswith("2"):
            raise OpsError(f"{service}: HTTP check returned {status}.")

    execute = [*compose, "exec", "-T", name]
    if service == "extraction":
        capture([*execute, "dotnet", "Companion.Extraction.dll", "--check-postgres"],
                "extraction PostgreSQL objects and grants check", timeout, deadline)
    if service in RABBIT_PROBES:
        capture([*execute, "dotnet", f"Companion.{RABBIT_PROBES[service]}.dll", "--check-rabbitmq"],
                f"{service} RabbitMQ connectivity check", timeout, deadline)
    ready_file = config.get("environment", {}).get("Health__WorkerReadyFile")
    if ready_file:
        capture([*execute, "test", "-f", ready_file], f"{service} subscription readiness check", timeout, deadline)


def wait_for_health(compose, services, configs, timeout, deploy_timeout):
    deadline = time.monotonic() + deploy_timeout
    pending = dict.fromkeys(services, "readiness check did not run")
    while time.monotonic() < deadline:
        pending = dict.fromkeys(services, "readiness check did not run")
        for service in services:
            if time.monotonic() >= deadline:
                break
            try:
                check_health(compose, service, configs[f"companion-{service}"], timeout, deadline)
                del pending[service]
            except OpsError as error:
                pending[service] = str(error)
        if not pending:
            for service in services:
                print(f"{service}: OK")
            return
        time.sleep(max(0, min(1, deadline - time.monotonic())))
    details = "\n".join(f"  {service}: {error}" for service, error in pending.items())
    raise OpsError(f"Deployment did not become ready within {deploy_timeout}s.\n{details}")


def main():
    os.environ["COMPOSE_REMOVE_ORPHANS"] = "false"
    os.environ["COMPOSE_PROFILES"] = "shared,stubs"
    action, *services = sys.argv[1:]
    project = os.environ["PROJECT_NAME"]
    if not re.fullmatch(r"companion-[a-z0-9][a-z0-9_-]*", project):
        raise OpsError("PROJECT_NAME must start with companion- and use lowercase letters, digits, hyphens or underscores.")
    env_file = os.environ["DEPLOY_ENV"]
    # Use one argument per value so deployment paths never become shell syntax.
    compose = [os.environ["DOCKER"], "compose", "--project-name", project, "--env-file", env_file,
               "--file", str(ROOT / "docker-compose.yml")]

    names = [f"companion-{service}" for service in services]
    if action == "clean":
        print(f"Cleanup will stop and remove these containers in {project}: {', '.join(names)}.", flush=True)
        print("Their container logs and writable layers will be removed.", flush=True)
        if os.environ.get("CONFIRM") != project:
            raise OpsError(f"Rerun with CONFIRM={project} to confirm.")
        model(compose)
        return subprocess.call([*compose, "rm", "--stop", "--force", *names])

    if action in {"deploy", "validate"}:
        check_secret_path(env_file, "DEPLOY_ENV")
    timeout = seconds("CHECK_TIMEOUT") if action in {"health", "deploy"} else None
    configs = model(compose, timeout if action == "health" else None)
    if action in {"deploy", "validate"}:
        api_mount = next((mount for mount in configs["companion-api"].get("volumes", [])
                          if mount["target"] == "/app/secrets.json"), None)
        if not api_mount or api_mount.get("type") != "bind" or not api_mount.get("read_only"):
            raise OpsError("The API secrets file requires a read-only bind mount in the Compose model.")
        check_secret_path(api_mount["source"], "COMPANION_API_SECRETS_FILE")
        if action == "deploy" and "api" in services and not Path(api_mount["source"]).is_file():
            raise OpsError("api: COMPANION_API_SECRETS_FILE must point to an existing JSON file.")
    if action == "validate":
        print(f"Compose model valid for {project}.")
    elif action == "deploy":
        for service, name in zip(services, names):
            check_settings(service, configs[name])
        deploy_timeout = seconds("DEPLOY_TIMEOUT")
        status = subprocess.call([*compose, "up", "--detach", "--build", "--no-deps", *names])
        if status:
            return status
        wait_for_health(compose, services, configs, timeout, deploy_timeout)
    elif action == "health":
        failed = False
        for service, name in zip(services, names):
            try:
                check_health(compose, service, configs[name], timeout)
                print(f"{service}: OK")
            except OpsError as error:
                print(error, file=sys.stderr)
                failed = True
        return int(failed)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except OpsError as error:
        sys.exit(str(error))
