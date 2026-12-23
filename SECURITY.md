# Security policy

This policy applies to the OnceGuard repository.

## Reporting a vulnerability

**Please do not report security vulnerabilities in public issues, discussions or pull requests.**

Use GitHub's private vulnerability reporting:
1. Open the **Security** tab of this repository.
2. Choose **Report a vulnerability**.

Or go to `https://github.com/Manish-1kumar/OnceGuard/security/advisories/new`. The report stays private between you and
the maintainers until a fix is released. This is the only reporting channel; there is no email address.

Please include:
- the package and version;
- the database and its version;
- the .NET version;
- what the issue is and what an attacker could do with it;
- the steps or a minimal project to reproduce it.

## What happens next

| Step | Target |
|---|---|
| Acknowledgement | Within 7 days |
| Assessment and a proposed disclosure timeline | Within 14 days |
| Fix for a confirmed critical issue | Within 14 days of confirmation |
| Fix for other confirmed issues | In the next release |
| Disclosure | A GitHub Security Advisory, with a CVE where one applies |

Reporters are credited in the advisory and the release notes unless they prefer not to be.

## Supported versions

| Product stage | Versions that receive security fixes |
|---|---|
| Before 1.0 | The latest minor release only |
| From 1.0 | The latest minor release, plus the previous minor release for 6 months after its successor ships |

## Practices in OnceGuard

- All SQL is parameterized. Schema and table names come only from validated configuration and are always quoted.
- No CLR type is ever created from a type name read from a database.
- Idempotency keys, fingerprints, payloads and connection strings are never logged in clear text.
- Leases use the database clock, and every state change is fenced by its lock token.
- Packages are published only through nuget.org Trusted Publishing (OIDC) from a protected, reviewed workflow. No API keys
  are stored in the repository.
