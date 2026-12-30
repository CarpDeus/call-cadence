# CallCadence - API Scheduler with Hangfire

CallCadence is a lightweight scheduler application built with .NET Core that uses Hangfire to run and manage timed API calls. Configure static endpoints, payloads, and authentication once and let CallCadence keep your integrations on beat.

## Architecture

This project is organized into three source projects:

```
src/
├── CallCadence.API/            # Web API + EF migrations + repositories + services
├── CallCadence.Models/         # Models shared by API and UI
└── CallCadence.UI/             # MudBlazor frontend project

tests/
├── CallCadence.UnitTests/        # NUnit unit tests
└── CallCadence.IntegrationTests/ # NUnit integration tests
```

## Features

- ✅ RESTful API for managing API call definitions
- ✅ Hangfire-powered job scheduling with cron expressions
- ✅ Support for various HTTP methods (GET, POST, PUT, DELETE, etc.)
- ✅ Custom payload and authentication header support
- ✅ Hangfire Dashboard for monitoring scheduled jobs
- ✅ Simplified project structure with dependency injection
- ✅ SQL Server database storage for API calls and execution logs
- ✅ Automatic archiving of API call modifications
- ✅ Comprehensive execution logging

## Getting Started

### Docker deploy
You can find a sample docker-compose files here:
- **[docker-compose.yml](docker-compose.yml)** - Docker compose including SQL Server express 
- **[docker-compose-local-sql.yml](docker-compose-local-sql.yml)** - Docker compose using a seperate SQL Server

#### Environmental Variables
| Variable | Description |
| -------- | ----------- |
| SA_PASSWORD | This is the password created for the sa account if including SQL Server in the docker compose. |
| ASPNETCORE_ENVIRONMENT | The environment represented, defaults to Production. |
| SENTRY_DSN | URI for Sentry or Bugsink if you are using it to log bugs |
| UI_URI | The URI for the Call Cadence UI Server. |
| API_URI | The URI for the Call Cadence API Server. |
| CALLCADENCE_DB | The connection string for the Call Cadence database if you are using a SQL Server outside of the docker stack. |
| CALLCADENCE_HANGFIRE_DB | The connection string for the Call Cadence hangfire database if you are using a SQL Server outside of the docker stack. |
| OAUTH_ENCRYPTION_KEY | Key used to encrypt stored OAuth secrets (at least 32 characters). Only required if you use OAuth configurations. |

### Reverse Proxy
Call Cadence works best with HTTPS and I have it running under [NPM](https://nginxproxymanager.com/).  It does require that websockets  several advanced settings are configured:

#### API 
```
proxy_buffer_size   16k;
proxy_buffers       8 16k;
proxy_busy_buffers_size 32k;

# harmless but recommended for the OIDC POST + large cookies
proxy_read_timeout  90s;
client_max_body_size 16m;
```

#### UI 
```
add_header 'Access-Control-Allow-Origin' '*';
add_header 'Access-Control-Allow-Methods' 'GET, POST, OPTIONS';
add_header 'Access-Control-Allow-Headers' 'DNT,User-Agent,X-Requested-With,If-Modified-Since,Cache-Control,Content-Type,Range';
add_header 'Access-Control-Expose-Headers' 'Content-Length,Content-Range';
add_header 'Access-Control-Allow-Credentials' 'true' always;
add_header 'Access-Control-Allow-Origin' '$http_origin' always;
```

### Database Setup

The application uses SQL Server for the permanent data store for both API call storage and Hangfire. It is your choice to either one or two databases, however, hangfire requires the database to exist so using one database allows for cleaner docker deploys.

### Authentication Configuration (JWT)

Authentication uses **JWT bearer tokens** so the UI and API can be deployed on **separate domains and servers**. The API issues a signed JWT on login/registration (and after SSO sign-in), and the UI sends it as a `Bearer` token on all API and SignalR calls. This is configured in the docker-compose.

### OAuth2/OIDC for API Calls

Admins can create OAuth configurations under **OAuth** in the navigation (`/settings/oauth`), then select one on any API call. A JWT is requested with the `client_credentials` grant and sent as `Authorization: Bearer <token>`, replacing any manually configured `Authorization` header.

| Authentication type | Token request fields |
| ------------------- | -------------------- |
| Client ID, username and application password | `client_id`, `username`, `password` |
| Client ID and encoded secret | `client_id`, `client_secret` (paste the already encoded value, e.g. authentik's base64 of `username:app-password`) |
| Client ID and client secret | `client_id`, `client_secret` (as issued by the provider) |

- Provide either the token endpoint, or the authority to discover it from `/.well-known/openid-configuration`.
- Scope is optional (space separated).
- Secrets are encrypted with AES-256-GCM using the `OAuth__EncryptionKey` setting. Generate one with `openssl rand -hex 32`. Changing it means re-entering all secrets.
- Tokens are cached in memory until shortly before they expire.
- Configurations are shared: any user who can edit an API call can attach one to it, and its token is sent to that call's URL.

## Cron Expression Examples

CallCadence uses standard cron expressions for scheduling:

- `0 0 * * *` - Daily at midnight
- `0 */6 * * *` - Every 6 hours
- `*/15 * * * *` - Every 15 minutes
- `0 9 * * 1-5` - Weekdays at 9 AM
- `0 0 1 * *` - First day of every month at midnight

For more examples, visit [crontab.guru](https://crontab.guru/)

## Documentation

For detailed information, see:
- **[API-USAGE.md](API-USAGE.md)** - Complete API usage guide with examples
- **[ARCHITECTURE-FirstPass.md](ARCHITECTURE-FirstPass.md)** - Original architecture overview

## License

See the [LICENSE](LICENSE) file for details.

## Support

For issues and questions:
- GitHub Issues: [Report an issue](https://github.com/CarpDeus/call-cadence-private/issues)

---

Built with ❤️ using .NET Core, Hangfire, and MudBlazor.
