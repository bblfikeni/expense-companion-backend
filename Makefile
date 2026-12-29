ROOT := $(abspath $(dir $(lastword $(MAKEFILE_LIST))))
DOCKER ?= docker
PYTHON ?= python3
PROJECT_NAME ?= companion-shared
CHECK_TIMEOUT ?= 25
DEPLOY_TIMEOUT ?= 60
DEV_PROJECT_NAME ?= sars-dev
DEV_SERVICES ?=

ifeq ($(origin DEPLOY_ENV),undefined)
DEPLOY_ENV := $(ROOT)/secrets/deployment.env
endif
# Preserve literal characters in command-line values when exporting to Python.
override DEPLOY_ENV := $(value DEPLOY_ENV)
override PROJECT_NAME := $(value PROJECT_NAME)
override DOCKER := $(value DOCKER)
override CONFIRM := $(value CONFIRM)
override RABBITMQ_CONTAINER := $(value RABBITMQ_CONTAINER)

override APPS := api web extraction notification
override SERVICES := $(APPS) realtime reporting scheduler
OPS := $(PYTHON) "$(ROOT)/infra/companion-ops.py"
DEV_COMPOSE := cd "$(ROOT)" && "$(DOCKER)" compose -p "$(DEV_PROJECT_NAME)" -f docker-compose-dev.yml

export DOCKER PROJECT_NAME DEPLOY_ENV CHECK_TIMEOUT DEPLOY_TIMEOUT CONFIRM
export RABBITMQ_CONTAINER
export COMPANION_API_HEALTH_URL COMPANION_WEB_HEALTH_URL COMPANION_REALTIME_HEALTH_URL

.PHONY: help validate-apps preflight-apps deploy-apps rollback-apps rotate-secrets provision-rabbitmq health-apps clean-apps \
	$(addprefix preflight-,$(SERVICES)) $(addprefix deploy-,$(SERVICES)) $(addprefix rollback-,$(SERVICES)) \
	$(addprefix health-,$(SERVICES)) $(addprefix clean-,$(SERVICES)) \
	dev-certs dev-config dev-build dev-rebuild dev-up dev-stop dev-status dev-logs

help:
	@printf '%s\n' \
	  'make dev-certs               Generate the local HTTPS leaf using the existing mkcert CA' \
	  'make dev-config              Validate the development Compose file' \
	  'make dev-build               Build dev images. Set DEV_SERVICES=web to build one service' \
	  'make dev-rebuild             Build dev images without cache' \
	  'make dev-up                  Build and start the HTTPS dev stack, then wait for readiness' \
	  'make dev-stop                Stop the dev stack and keep its volumes' \
	  'make dev-status              Show dev service and health status' \
	  'make dev-logs                Follow dev logs. Set DEV_SERVICES=api to filter' \
	  '' \
	  'make validate-apps           Validate the application Compose model offline' \
	  'make preflight-apps          Build and check a candidate without replacing running services' \
	  'make deploy-apps             Build and start API, web, extraction and notification' \
	  'make rollback-apps           Restore the previous verified release' \
	  'make rotate-secrets          Recreate API, Extraction and Notification with the production secret file' \
	  'make provision-rabbitmq      Add the Companion vhost and users on RABBITMQ_CONTAINER' \
	  'make health-apps             Check API, web and worker health and shared dependencies' \
	  'make clean-apps              Stop and remove Companion service containers' \
	  'make deploy-<service>        Build and start one Companion service' \
	  'make preflight-<service>     Check one candidate service' \
	  'make rollback-<service>      Restore the previous release of one service' \
	  'make health-<service>        Check one Companion service' \
	  'make clean-<service>         Stop and remove one Companion service container' \
	  'Services: api web extraction notification realtime reporting scheduler' \
	  'Set CONFIRM to the project name to authorize cleanup. Cleanup prints its scope.' \
	  'Setup and settings: README.md, Shared infrastructure deployment.'

dev-certs:
	@cd "$(ROOT)" && node web/scripts/setup-https.mjs --compose

dev-config:
	@$(DEV_COMPOSE) config --quiet

dev-build:
	@$(DEV_COMPOSE) build $(DEV_SERVICES)

dev-rebuild:
	@$(DEV_COMPOSE) build --no-cache $(DEV_SERVICES)

dev-up:
	@test -s "$(ROOT)/.dev-tls/localhost.pem" && test -s "$(ROOT)/.dev-tls/localhost-key.pem" || \
	  { printf '%s\n' 'Local TLS files are missing. Run make dev-certs first.' >&2; exit 1; }
	@$(DEV_COMPOSE) up -d --build --wait

dev-stop:
	@$(DEV_COMPOSE) stop

dev-status:
	@$(DEV_COMPOSE) ps --all

dev-logs:
	@$(DEV_COMPOSE) logs --follow $(DEV_SERVICES)

validate-apps:
	@$(OPS) validate

preflight-apps:
	@$(OPS) preflight $(APPS)

deploy-apps:
	@$(OPS) deploy $(APPS)

rollback-apps:
	@$(OPS) rollback $(APPS)

rotate-secrets:
	@$(OPS) rotate api extraction notification

provision-rabbitmq:
	@$(OPS) provision-rabbitmq

health-apps:
	@$(OPS) health $(APPS)

clean-apps:
	@$(OPS) clean $(SERVICES)

$(addprefix deploy-,$(SERVICES)): deploy-%:
	@$(OPS) deploy $*

$(addprefix preflight-,$(SERVICES)): preflight-%:
	@$(OPS) preflight $*

$(addprefix rollback-,$(SERVICES)): rollback-%:
	@$(OPS) rollback $*

$(addprefix health-,$(SERVICES)): health-%:
	@$(OPS) health $*

$(addprefix clean-,$(SERVICES)): clean-%:
	@$(OPS) clean $*
