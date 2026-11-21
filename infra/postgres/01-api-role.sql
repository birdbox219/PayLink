-- Run once by the official image on an empty volume. The API never uses the owner login.
\getenv api_password PAYLINK_API_PASSWORD
CREATE ROLE paylink_api LOGIN PASSWORD :'api_password';
GRANT CONNECT ON DATABASE paylink TO paylink_api;
