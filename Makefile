ROOT := $(abspath $(dir $(lastword $(MAKEFILE_LIST))))
DOCKER ?= docker
PYTHON ?= python3
PROJECT_NAME ?= companion-shared
CHECK_TIMEOUT ?= 25
DEPLOY_TIMEOUT ?= 60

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

export DOCKER PROJECT_NAME DEPLOY_ENV CHECK_TIMEOUT DEPLOY_TIMEOUT CONFIRM
export RABBITMQ_CONTAINER
export COMPANION_API_HEALTH_URL COMPANION_WEB_HEALTH_URL COMPANION_REALTIME_HEALTH_URL

.PHONY: help validate-apps preflight-apps deploy-apps rollback-apps rotate-secrets provision-rabbitmq health-apps clean-apps \
	$(addprefix preflight-,$(SERVICES)) $(addprefix deploy-,$(SERVICES)) $(addprefix rollback-,$(SERVICES)) \
	$(addprefix health-,$(SERVICES)) $(addprefix clean-,$(SERVICES))

help:
	@printf '%s\n' \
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
