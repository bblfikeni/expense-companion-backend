"""Run the root Makefile's scoped deployment, health and cleanup commands."""

import fcntl
import ipaddress
import json
import os
import re
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from copy import deepcopy
from uuid import uuid4
from pathlib import Path
from urllib.parse import unquote, urlsplit


ROOT = Path(__file__).resolve().parents[1]
SECRET_PATH = "/run/secrets/secret.json"
REQUIRED_SECRETS = {
    "api": ("ConnectionStrings:CompanionDb", "RabbitMq:ConnectionString", "Auth:Jwt:SigningKey", "Auth:Otps:Pepper"),
    "extraction": ("ConnectionStrings:ExtractionDb", "RabbitMq:ConnectionString"),
    "notification": ("RabbitMq:ConnectionString", "Resend:ApiKey", "Resend:From"),
}
ENDPOINTS = {"api": "/health", "web": "/", "realtime": "/health"}
RABBIT_PROBES = {
    "api": "Api",
    "extraction": "Extraction",
    "notification": "Notification",
}
RESERVED_VHOSTS = {"", "/", "bot", "prod"}


class OpsError(Exception):
    pass


def seconds(name):
    value = os.environ[name]
    if not value.isdecimal() or int(value) < 1:
        raise OpsError(f"Set {name} to a positive number of seconds.")
    return int(value)


def capture(command, description, timeout=None, deadline=None, *, stdin=None):
    if deadline is not None:
        timeout = min(timeout, deadline - time.monotonic())
        if timeout <= 0:
            raise OpsError("Deployment readiness deadline expired.")
    try:
        result = subprocess.run(command, input=stdin, capture_output=True, text=True, timeout=timeout)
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
    ))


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


def production_secret_path(configs):
    paths = set()
    for service in REQUIRED_SECRETS:
        config = configs[f"companion-{service}"]
        mount = next((entry for entry in config.get("volumes", []) if entry["target"] == SECRET_PATH), {})
        if (
            mount.get("type") != "bind"
            or not mount.get("read_only")
            or mount.get("bind", {}).get("create_host_path") is not False
            or not mount.get("source")
            or config.get("environment", {}).get("SECRETS_FILE_PATH") != SECRET_PATH
        ):
            raise OpsError(f"{service}: secret.json requires an explicit read-only file mount.")
        check_secret_path(mount["source"], "COMPANION_SECRETS_FILE")
        paths.add(Path(mount["source"]).resolve())
    if len(paths) != 1:
        raise OpsError("The production services must use the same secret.json.")
    return paths.pop()


def read_production_secrets(path):
    def case_insensitive_object(pairs):
        result = {}
        for key, value in pairs:
            key = key.lower()
            if key in result:
                raise ValueError("Duplicate JSON key")
            result[key] = value
        return result

    try:
        settings = json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=case_insensitive_object)
        if isinstance(settings, dict):
            return settings
    except (OSError, ValueError):
        pass
    raise OpsError("COMPANION_SECRETS_FILE must point to a readable JSON object.") from None


def has_secret(settings, service, path):
    value = settings.get(service)
    for key in path.lower().split(":"):
        if not isinstance(value, dict):
            return False
        value = value.get(key)
    return isinstance(value, str) and bool(value.strip())


def check_settings(service, config, secrets=None):
    env = config.get("environment", {})
    if service in RABBIT_PROBES and env.get("RabbitMq__RequiredVirtualHost", "").strip() in RESERVED_VHOSTS:
        raise OpsError("Set COMPANION_RABBITMQ_VHOST to the provisioned Companion-only virtual host.")
    required_env = []
    if service == "api" and not env.get("Cors__AllowedOrigins", "").strip():
        required_env.append("COMPANION_WEB_ORIGIN")
    if service == "web" and not config["build"]["args"]["VITE_COMPANION_API_URL"].strip():
        required_env.append("COMPANION_WEB_API_URL")
    if required_env:
        raise OpsError(f"{service}: set {', '.join(required_env)} in DEPLOY_ENV or the environment.")
    missing = [path for path in REQUIRED_SECRETS.get(service, ()) if not has_secret(secrets or {}, service, path)]
    if missing:
        keys = ", ".join(f"{service.title()}:{path}" for path in missing)
        raise OpsError(f"Set {keys} in secret.json for the production {service} service.")
    if service == "web" and not is_valid_public_origin(config["build"]["args"].get("VITE_PUBLIC_ORIGIN", "")):
        raise OpsError(
            "web: set COMPANION_PUBLIC_ORIGIN to an absolute HTTPS origin without credentials, path, query or fragment."
        )


def rabbitmq_credentials(connection):
    if connection.lower().startswith(("amqp://", "amqps://")):
        if any(char.isspace() or ord(char) < 32 for char in connection):
            raise ValueError
        address = urlsplit(connection)
        userinfo = address.netloc.rpartition("@")[0]
        path = address.path.removeprefix("/")
        if not address.hostname or userinfo.count(":") != 1 or "/" in path or path in {".", ".."}:
            raise ValueError
        return tuple(unquote(value, errors="strict") for value in (path, address.username, address.password))

    settings = {}
    for entry in connection.split(";"):
        if not entry.strip():
            continue
        key, separator, value = entry.partition("=")
        key = key.strip().lower()
        if not separator or not key or key in settings:
            raise ValueError
        settings[key] = value
    if not settings.get("host"):
        raise ValueError
    return tuple(settings[key] for key in ("virtualhost", "username", "password"))


def configured_rabbitmq_users(configs, secrets):
    users = {}
    vhosts = set()
    for service in RABBIT_PROBES:
        location = f"{service.title()}:RabbitMq:ConnectionString"
        if not has_secret(secrets, service, "RabbitMq:ConnectionString"):
            raise OpsError(f"Set {location} in secret.json.")
        try:
            vhost, user, password = rabbitmq_credentials(secrets[service]["rabbitmq"]["connectionstring"])
            if password != password.strip() or any(not value.strip() or any(ord(char) < 32 or ord(char) == 127 for char in value)
                   for value in (vhost, user, password)) or any(value.startswith("-") for value in (vhost, user)):
                raise ValueError
        except (KeyError, TypeError, ValueError):
            raise OpsError(f"{location} needs an explicit host, virtual host, username and single-line password without surrounding whitespace.") from None
        expected = configs[f"companion-{service}"]["environment"]["RabbitMq__RequiredVirtualHost"]
        if vhost.strip() in RESERVED_VHOSTS or vhost == "companion-dev-mail" or vhost != expected:
            raise OpsError(f"{location} must use the dedicated production vhost in COMPANION_RABBITMQ_VHOST.")
        if user == "guest" or (user in users and users[user] != password):
            raise OpsError("Use a dedicated RabbitMQ user and the same password wherever that user appears in secret.json.")
        vhosts.add(vhost)
        users[user] = password
    if len(vhosts) != 1:
        raise OpsError("All Companion services must use the same RabbitMQ virtual host.")
    return vhosts.pop(), users


def provision_rabbitmq(configs, container, timeout):
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]*", container):
        raise OpsError("Set RABBITMQ_CONTAINER to a running node of the existing RabbitMQ cluster.")
    vhost, users = configured_rabbitmq_users(configs, read_production_secrets(production_secret_path(configs)))
    cli = docker("exec", "-i", container, "rabbitmqctl", "--quiet")
    # Relay Docker's stdin through a local pipe for RabbitMQ's password prompt.
    password_cli = docker("exec", "-i", container, "/bin/sh", "-ec",
                          'IFS= read -r password; printf "%s\\n" "$password" | rabbitmqctl "$@"',
                          "rabbitmqctl")

    def rows(*args):
        result = capture([*cli, *args, "--formatter", "json"], f"RabbitMQ {args[0]} on the selected node", timeout)
        try:
            return json.loads(result)
        except ValueError:
            raise OpsError(f"RabbitMQ {args[0]} did not return JSON.") from None

    existing_vhosts = {row["name"] for row in rows("list_vhosts", "name")}
    existing_users = {row["user"]: row["tags"] for row in rows("list_users")}
    needs_permissions = set(users)
    for user in users.keys() & existing_users.keys():
        permissions = rows("list_user_permissions", user)
        if existing_users[user] or any(rule["vhost"] != vhost for rule in permissions):
            raise OpsError("An existing RabbitMQ user has tags or access outside the Companion vhost. Use a dedicated account.")
        if permissions:
            needs_permissions.remove(user)
        capture([*password_cli, "authenticate_user", user], "RabbitMQ existing account authentication", timeout,
                stdin=users[user] + "\n")

    if vhost not in existing_vhosts:
        capture([*cli, "add_vhost", vhost], "RabbitMQ Companion virtual host creation", timeout)
    for user, password in users.items():
        if user not in existing_users:
            capture([*password_cli, "add_user", user], "RabbitMQ Companion account creation", timeout, stdin=password + "\n")
            capture([*password_cli, "authenticate_user", user], "RabbitMQ new account authentication", timeout, stdin=password + "\n")
        if user in needs_permissions:
            capture([*cli, "set_permissions", "-p", vhost, user, ".*", ".*", ".*"],
                    "RabbitMQ Companion virtual host permission grant", timeout)
    print(f"RabbitMQ virtual host {vhost} provisioned. Verified {len(users)} configured account(s).")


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
    results = dict.fromkeys(services, "readiness check did not run")

    def probe(service):
        try:
            probe_deadline = min(deadline, time.monotonic() + timeout)
            check_health(compose, service, configs[f"companion-{service}"], timeout, probe_deadline)
            return None
        except OpsError as error:
            return str(error)

    with ThreadPoolExecutor(max_workers=len(services)) as executor:
        while time.monotonic() < deadline:
            pending = [service for service in services if results[service] is not None]
            results.update(zip(pending, executor.map(probe, pending)))
            if all(result is None for result in results.values()):
                for service in services:
                    print(f"{service}: OK")
                return
            time.sleep(max(0, min(1, deadline - time.monotonic())))

    details = "\n".join(f"  {service}: {result or 'OK'}" for service, result in results.items())
    raise OpsError(f"Deployment did not become ready within {deploy_timeout}s.\n{details}")


def check_deployment_settings(configs, services):
    secret_path = production_secret_path(configs)
    secrets = read_production_secrets(secret_path) if any(service in REQUIRED_SECRETS for service in services) else None
    for service in services:
        check_settings(service, configs[f"companion-{service}"], secrets)
    return secret_path


def preflight(compose, services, timeout, legacy_api=False):
    for service in services:
        if service not in REQUIRED_SECRETS:
            continue
        name = f"companion-{service}"
        run = [*compose, "run", "--rm", "--no-deps", "--pull", "never", "-T"]
        capture([*run, "--entrypoint", "/bin/sh", name, "-ec", 'test -r "$SECRETS_FILE_PATH"'],
                f"{service}: read-only secret file access as the runtime user", timeout)
        if service == "api" and not legacy_api:
            capture([*run, name, "--check-schema"],
                    "API schema check. Have the database owner apply pending migrations before deploying", timeout)
        elif service == "extraction":
            capture([*run, name, "--check-postgres"], "Extraction PostgreSQL objects and grants check", timeout)
        rabbit_args = ["Companion.Notification.dll"] if service == "notification" else []
        capture([*run, name, *rabbit_args, "--check-rabbitmq"], f"{service} RabbitMQ connectivity check", timeout)


def docker(*args):
    return [os.environ["DOCKER"], *args]


def compose_base(project):
    return docker("compose", "--project-name", project, "--project-directory", str(ROOT))


def release_model(config, names, include_build=False):
    services = {
        name: {key: value for key, value in config["services"][name].items() if include_build or key != "build"}
        for name in names
    }
    networks = {network for service in services.values() for network in service.get("networks", {})}
    return {**{key: config[key] for key in ("volumes", "configs", "secrets") if key in config},
            "networks": {name: config["networks"][name] for name in networks}, "services": services}


def use_secret_path(config, path):
    for service in config["services"].values():
        for mount in service.get("volumes", []):
            if mount["target"] == SECRET_PATH:
                mount["source"] = str(path)


def escape_interpolation(value):
    # A rendered Compose file is still interpolated on its next read.
    if isinstance(value, str):
        return value.replace("$", "$$")
    if isinstance(value, dict):
        return {key: escape_interpolation(child) for key, child in value.items()}
    if isinstance(value, list):
        return [escape_interpolation(child) for child in value]
    return value


@contextmanager
def frozen_compose(project, config):
    with tempfile.TemporaryDirectory(prefix="model-", dir=ROOT / "secrets" / "releases") as directory:
        path = Path(directory) / "compose.json"
        path.write_text(json.dumps(escape_interpolation(config)), encoding="utf-8")
        yield [*compose_base(project), "--env-file", os.devnull, "--file", str(path)]


@contextmanager
def release_lock(project, timeout):
    context = capture(docker("context", "show"), "Docker context resolution", timeout)
    if not os.environ.get("DOCKER_HOST") and not os.environ.get("DOCKER_CONTEXT"):
        os.environ["DOCKER_CONTEXT"] = context
    engine = capture(docker("info", "--format", "{{.ID}}"), "Docker engine resolution", timeout)
    # Lock per engine and project, including when several named contexts address one engine.
    if not re.fullmatch(r"[A-Za-z0-9_.:-]+", engine) or engine in {".", ".."}:
        raise OpsError("Docker did not return a valid engine identity.")
    directory = ROOT / "secrets" / "releases" / engine.replace(":", "-") / project
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    with (directory / "lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise OpsError(f"Another operation is running for {project} on Docker context {context}.") from None
        yield directory / "state.json"


def read_state(path):
    if not path.exists():
        return {"current": {}, "previous": {}}
    try:
        state = json.loads(path.read_text(encoding="utf-8"))
        if isinstance(state, dict) and all(isinstance(state.get(key), dict) for key in ("current", "previous")):
            return state
    except (OSError, ValueError):
        pass
    raise OpsError(f"Could not read release state at {path}.") from None


def write_state(path, state):
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as stream:
            pending = Path(stream.name)
            try:
                json.dump(state, stream)
                stream.flush()
                os.fsync(stream.fileno())
                pending.replace(path)
            finally:
                pending.unlink(missing_ok=True)
    except OSError:
        raise OpsError(f"Could not persist release state at {path}.") from None


def image_id(ref, timeout):
    return capture(docker("image", "inspect", "--format", "{{.Id}}", ref), "Local release image lookup", timeout)


def running_container(compose, name, timeout):
    containers = capture([*compose, "ps", "--status", "running", "-q", name],
                         f"{name} running container lookup", timeout).splitlines()
    if len(containers) > 1:
        raise OpsError(f"{name}: rollback requires one running container per service.")
    return containers[0] if containers else None


def snapshot_running(compose, config, names, current, project, timeout):
    snapshots = {}
    for name in names:
        container = running_container(compose, name, timeout)
        if container is None:
            continue
        if current.get(name, {}).get("container") == container:
            snapshots[name] = current[name]
            continue

        previous_image = capture(docker("inspect", "--format", "{{.Image}}", container),
                                 f"{name} running image lookup", timeout)
        tag = f"{project}/{name}:baseline-{uuid4().hex}"
        capture(docker("image", "tag", previous_image, tag), f"{name} rollback image retention", timeout)
        previous_model = release_model(config, [name])
        previous_model["services"][name]["image"] = previous_image
        snapshots[name] = {"container": container, "model": previous_model, "legacy": True}
        print(f"{name}: retained the existing image. First-run rollback uses the supplied deployment settings.", flush=True)
    return snapshots


def run_release(project, config, services, timeout, deploy_timeout, recreate=False):
    names = [f"companion-{service}" for service in services]
    with frozen_compose(project, config) as compose:
        flags = ["--force-recreate"] if recreate else []
        capture([*compose, "up", "--detach", "--no-build", "--pull", "never", "--no-deps", *flags, *names],
                "Release container startup", timeout)
        wait_for_health(compose, services, config["services"], timeout, deploy_timeout)
        snapshots = {}
        for name in names:
            container = running_container(compose, name, timeout)
            if container is None:
                raise OpsError(f"{name} stopped before the release could be recorded.")
            snapshots[name] = {"container": container, "model": release_model(config, [name])}
        return snapshots


def restore_release(project, config, names, snapshots, timeout, deploy_timeout):
    restored, errors = {}, []
    for name in names:
        try:
            if name in snapshots:
                snapshot = snapshots[name]
                with frozen_compose(project, snapshot["model"]) as compose:
                    unchanged = running_container(compose, name, timeout) == snapshot["container"]
                if unchanged:
                    restored[name] = snapshot
                else:
                    restored[name] = run_release(project, snapshot["model"], [name.removeprefix("companion-")],
                                                 timeout, deploy_timeout, recreate=True)[name]
                    if snapshot.get("legacy"):
                        restored[name]["legacy"] = True
            else:
                with frozen_compose(project, release_model(config, [name])) as compose:
                    capture([*compose, "rm", "--stop", "--force", name],
                            f"{name} failed first release cleanup", timeout)
        except OpsError as error:
            errors.append(f"{name}: {error}")
    return restored, errors


def rollout(compose, project, config, services, state_path, state, timeout, deploy_timeout, recreate=False,
            legacy_api=False):
    names = [f"companion-{service}" for service in services]
    previous = snapshot_running(compose, config, names, state["current"], project, timeout)
    # Persist the recovery point before changing a container, including on the first managed release.
    recovery = state.setdefault("recovery", {})
    pending_before = set(recovery)
    for name in names:
        recovery.setdefault(name, previous.get(name))
    write_state(state_path, state)
    try:
        active = run_release(project, config, services, timeout, deploy_timeout, recreate)
    except (OpsError, KeyboardInterrupt) as error:
        restored, errors = restore_release(project, config, names, previous, timeout, deploy_timeout)
        state["current"].update(restored)
        if not errors:
            for name in set(names) - previous.keys():
                state["current"].pop(name, None)
            for name in set(names) - pending_before:
                recovery.pop(name, None)
            if not recovery:
                state.pop("recovery", None)
        write_state(state_path, state)
        reason = str(error) or "Deployment interrupted"
        if errors:
            raise OpsError(f"{reason}\nRollback incomplete:\n" + "\n".join(errors)) from None
        raise OpsError(f"{reason}\nThe previous services were restored where available.") from None
    for name in names:
        state["previous"].pop(name, None)
    if legacy_api and "companion-api" in active:
        active["companion-api"]["legacy"] = True
    state["previous"].update(previous)
    state["current"].update(active)
    for name in names:
        recovery.pop(name, None)
    if not recovery:
        state.pop("recovery", None)
    write_state(state_path, state)


def deploy_or_preflight(compose, project, services, state_path, timeout, action):
    os.environ["COMPANION_RELEASE_TAG"] = f"release-{uuid4().hex}"
    config = model(compose, timeout)
    secret_path = check_deployment_settings(config["services"], services)
    names = [f"companion-{service}" for service in services]
    print(f"Building {os.environ['COMPANION_RELEASE_TAG']} for {', '.join(services)}.", flush=True)
    with frozen_compose(project, release_model(config, names, include_build=True)) as build:
        result = subprocess.call([*build, "build", *names])
    if result:
        return result
    release = release_model(config, names)
    use_secret_path(release, secret_path)
    for service in release["services"].values():
        service["image"] = image_id(service["image"], timeout)

    with frozen_compose(project, release) as candidate:
        preflight(candidate, services, timeout)
        if action == "preflight":
            print("Candidate preflight OK. Running services were left in place.")
        else:
            rollout(candidate, project, release, services, state_path, read_state(state_path),
                    timeout, seconds("DEPLOY_TIMEOUT"))
    return 0


def restore_or_rotate(compose, project, services, state_path, timeout, action):
    state = read_state(state_path)
    names = [f"companion-{service}" for service in services]
    if action == "rotate":
        requested = model(compose, timeout)
        secret_path = check_deployment_settings(requested["services"], services)
        snapshots = state["current"]
    else:
        snapshots = {**state["previous"], **state.get("recovery", {})}
    missing = [name for name in names if not snapshots.get(name)]
    if missing:
        raise OpsError(f"No recorded {action} release for {', '.join(missing)}.")

    # Restore each recorded service with the network configuration that it used on that release.
    # A grouped rollback requires those definitions to agree across the selected services.
    release = {"services": {}}
    for name in names:
        saved = snapshots[name]["model"]
        for section, entries in saved.items():
            target = release.setdefault(section, {})
            for key, settings in entries.items():
                if key in target and target[key] != settings:
                    raise OpsError(f"Recorded {section} differ across the selected services. Roll back services individually.")
                target[key] = deepcopy(settings)
    if action == "rotate":
        use_secret_path(release, secret_path)
    with frozen_compose(project, release) as candidate:
        if action == "rotate":
            for name in names:
                if snapshots[name].get("legacy") or running_container(candidate, name, timeout) != snapshots[name]["container"]:
                    raise OpsError(f"{name}: the running container differs from the recorded release. Deploy it before rotating secrets.")
        api_snapshot = snapshots.get("companion-api") or {}
        legacy_api = api_snapshot.get("legacy", False)
        preflight(candidate, services, timeout, legacy_api=legacy_api)
        rollout(candidate, project, release, services, state_path, state, timeout, seconds("DEPLOY_TIMEOUT"),
                recreate=True, legacy_api=legacy_api)
    return 0


def main():
    os.environ["COMPOSE_REMOVE_ORPHANS"] = "false"
    os.environ["COMPOSE_PROFILES"] = "shared,stubs"
    action, *services = sys.argv[1:]
    project = os.environ["PROJECT_NAME"]
    if not re.fullmatch(r"companion-[a-z0-9][a-z0-9_-]*", project):
        raise OpsError("PROJECT_NAME must start with companion- and use lowercase letters, digits, hyphens or underscores.")
    env_file = os.environ["DEPLOY_ENV"]
    compose = [*compose_base(project), "--env-file", env_file, "--file", str(ROOT / "docker-compose.yml")]

    if action in {"deploy", "preflight", "rotate", "validate", "provision-rabbitmq"}:
        check_secret_path(env_file, "DEPLOY_ENV")
    if action == "validate":
        production_secret_path(model(compose)["services"])
        print(f"Compose model valid for {project}.")
        return 0

    timeout = seconds("CHECK_TIMEOUT")
    names = [f"companion-{service}" for service in services]
    if action == "provision-rabbitmq":
        container = os.environ.get("RABBITMQ_CONTAINER", "")
        if not container:
            raise OpsError("Set RABBITMQ_CONTAINER to a running node of the existing RabbitMQ cluster.")
        with release_lock(project, timeout):
            provision_rabbitmq(model(compose, timeout)["services"], container, timeout)
        return 0
    if action == "health":
        configs = model(compose, timeout)["services"]
        failed = False
        for service, name in zip(services, names):
            try:
                check_health(compose, service, configs[name], timeout)
                print(f"{service}: OK")
            except OpsError as error:
                print(error, file=sys.stderr)
                failed = True
        return int(failed)

    if action == "clean":
        print(f"Cleanup will stop and remove these containers in {project}: {', '.join(names)}.", flush=True)
        print("Their container logs and writable layers will be removed.", flush=True)
        if os.environ.get("CONFIRM") != project:
            raise OpsError(f"Rerun with CONFIRM={project} to confirm.")

    with release_lock(project, timeout) as state_path:
        if action == "clean":
            model(compose, timeout)
            return subprocess.call([*compose, "rm", "--stop", "--force", *names])
        if action in {"deploy", "preflight"}:
            return deploy_or_preflight(compose, project, services, state_path, timeout, action)
        if action in {"rollback", "rotate"}:
            return restore_or_rotate(compose, project, services, state_path, timeout, action)
    raise OpsError(f"Unknown deployment action: {action}")


if __name__ == "__main__":
    try:
        sys.exit(main())
    except OpsError as error:
        sys.exit(str(error))
