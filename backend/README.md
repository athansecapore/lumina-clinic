# Lumina API foundation — demo only
This is a separate .NET 10 / PostgreSQL backend. The public GitHub Pages frontend is still local-storage-only and is NOT connected to this API. No production accounts or real patient data. Do not deploy for clinical use.

## Local setup
1. Install .NET 10 SDK and PostgreSQL. Create a dedicated demo database and apply schema.sql using psql. Use a restricted runtime database account with SELECT on treatments and SELECT/INSERT/UPDATE on appointments.
2. Run `dotnet run -- --hash-password` from backend and enter a unique development password (at least 16 characters). The hash is printed. The terminal may echo your input; use a private terminal.
3. Set environment variables securely outside the repository:
   - ConnectionStrings__Clinic: Npgsql connection string (use verified TLS for remote database).
   - Admin__PasswordHash: generated hash.
   - Jwt__Key: at least 32 cryptographically random bytes, base64 encoded (e.g. openssl rand -base64 32).
   - Frontend__Origin: exact trusted origin (default GitHub Pages origin; restrict to a dedicated origin before connecting real data).
4. Run `dotnet run`. Use HTTPS outside local development. For container builds use backend as Docker context. Never commit secrets.
5. Check GET /health and GET /api/treatments. POST /api/auth/login with username admin and password; use Bearer token for GET /api/admin/appointments and PATCH /api/admin/appointments/{id}.
6. POST /api/appointments with {"treatmentId":"s1","date":"YYYY-MM-DD","time":"10:00:00","alias":"Demo Customer"} using a future non-Sunday date. Duplicate or overlapping slots should return 409. Only fictional aliases are supported; one shared clinic resource.

## Before hosting or integrating
Build and run automated integration tests for auth, concurrent booking, CORS, validation and DB migrations. Implement public availability endpoint, per-user identity, staff permissions, audit trail, tenant separation, secret rotation, TLS, backups, retention and privacy review. The initial fixed-window limits are process-local. No patient records or payment details until these controls are verified. No cloud database or API has been provisioned yet.
