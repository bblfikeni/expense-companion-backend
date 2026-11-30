.PHONY: help test-db test-rabbitmq test-rabbitvh check-all

help:
	@echo 'Available targets:'
	@echo '  make help          - Show this help'
	@echo '  make test-db       - Test PostgreSQL connection'
	@echo '  make test-rabbitmq - Test RabbitMQ (default vhost)'
	@echo '  make test-rabbitvh - Test RabbitMQ with virtual host: compnion'
	@echo '  make check-all     - Run all tests'

test-db:
	@echo 'Testing PostgreSQL connection...'
	@PGPASSWORD=change-me psql -h localhost -p 5433 -U companion -d companion -c "SELECT 1;" 2>&1 | head -5

test-rabbitmq:
	@echo 'Testing RabbitMQ management API (default vhost)...'
	@curl -s -u companion:change-me http://localhost:15672/api/overview 2>&1 | head -c 100

test-rabbitvh:
	@echo 'Testing RabbitMQ with virtual host: compnion'
	@echo 'User: comp, Password: SarsCom!23'
	@curl -s -u comp:SarsCom!23 http://localhost:15672/api/overview 2>&1 | head -c 100
	@echo ''
	@echo 'Checking virtual host exists...'
	@curl -s -u comp:SarsCom!23 http://localhost:15672/api/vhosts 2>&1 | python3 -c "import sys,json; data=json.load(sys.stdin); vhosts=[v['name'] for v in data]; print('Virtual hosts:', vhosts); print('compnion exists:' , 'compnion' in vhosts)"

check-all: test-db test-rabbitmq test-rabbitvh

.PHONY: help test-db test-rabbitmq test-rabbitvh check-all
