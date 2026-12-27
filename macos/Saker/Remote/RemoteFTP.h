// FTP and FTPS transfers with the system's libcurl. curl_easy_setopt is variadic, which Swift cannot call, so this
// small wrapper sets the options. Only the ftp and ftps protocols are allowed, and certificates are always checked.
#ifndef SAKER_REMOTE_FTP_H
#define SAKER_REMOTE_FTP_H

#include <stddef.h>

typedef enum {
    SakerFTPPlain = 0,
    SakerFTPExplicitTLS = 1, // AUTH TLS, required for the control and data connections
    SakerFTPImplicitTLS = 2  // TLS from the first byte (port 990)
} SakerFTPSecurity;

typedef struct {
    const char *url;      // ftp:// or, for implicit TLS, ftps://; without user name or password
    const char *user;     // NULL signs in as "anonymous"
    const char *password;
    SakerFTPSecurity security;
    const char *command;  // a listing command in place of LIST, or NULL
    int infoOnly;         // only the size and date of a file
    long long resumeFrom;
    const char *caFile;   // tests only; NULL uses the system's certificates
    const char *proxy;    // a socks5h:// address; NULL connects directly
    long connectTimeout;  // seconds
    size_t (*write)(const void *bytes, size_t length, void *context); // returns length, or less to stop
    int (*progress)(long long received, long long expected, void *context); // non-zero stops the transfer
    void *context;
} SakerFTPRequest;

typedef struct {
    int code;             // a CURLcode; 0 is success
    long response;        // the server's last FTP reply
    long long size;       // -1 when unknown
    long long modified;   // seconds since 1970, -1 when unknown
    char message[256];
} SakerFTPResult;

SakerFTPResult SakerFTPPerform(const SakerFTPRequest *request);

#endif
