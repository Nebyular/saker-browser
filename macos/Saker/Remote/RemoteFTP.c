#include "RemoteFTP.h"
#include <curl/curl.h>
#include <pthread.h>
#include <string.h>

static pthread_once_t once = PTHREAD_ONCE_INIT;
static void start(void) { curl_global_init(CURL_GLOBAL_DEFAULT); }

static size_t writeBytes(char *bytes, size_t size, size_t count, void *context) {
    const SakerFTPRequest *request = context;
    return request->write ? request->write(bytes, size * count, request->context) : size * count;
}

static int report(void *context, curl_off_t expected, curl_off_t received, curl_off_t a, curl_off_t b) {
    const SakerFTPRequest *request = context;
    (void)a; (void)b;
    return request->progress ? request->progress(received, expected, request->context) : 0;
}

SakerFTPResult SakerFTPPerform(const SakerFTPRequest *request) {
    SakerFTPResult result = { .code = CURLE_FAILED_INIT, .size = -1, .modified = -1 };
    pthread_once(&once, start);
    CURL *curl = curl_easy_init();
    if (!curl) return result;

    CURLcode set = CURLE_OK;
#define SET(option, value) do { if (set == CURLE_OK) set = curl_easy_setopt(curl, option, value); } while (0)
    SET(CURLOPT_ERRORBUFFER, result.message);
    SET(CURLOPT_PROTOCOLS_STR, "ftp,ftps");
    SET(CURLOPT_URL, request->url);
    SET(CURLOPT_USERNAME, request->user ? request->user : "anonymous");
    SET(CURLOPT_PASSWORD, request->password ? request->password : "anonymous@");
    // An empty address also stops libcurl from reading a proxy from the environment.
    SET(CURLOPT_PROXY, request->proxy ? request->proxy : "");
    SET(CURLOPT_NETRC, (long)CURL_NETRC_IGNORED);
    SET(CURLOPT_NOSIGNAL, 1L);
    SET(CURLOPT_SSL_VERIFYPEER, 1L);
    SET(CURLOPT_SSL_VERIFYHOST, 2L);
    SET(CURLOPT_SSLVERSION, (long)CURL_SSLVERSION_TLSv1_2);
    SET(CURLOPT_USE_SSL, (long)(request->security == SakerFTPPlain ? CURLUSESSL_NONE : CURLUSESSL_ALL));
    if (request->caFile) SET(CURLOPT_CAINFO, request->caFile);
    // The server cannot send the data connection to another computer.
    SET(CURLOPT_FTP_SKIP_PASV_IP, 1L);
    SET(CURLOPT_CONNECTTIMEOUT, request->connectTimeout);
    SET(CURLOPT_SERVER_RESPONSE_TIMEOUT, 30L);
    SET(CURLOPT_LOW_SPEED_LIMIT, 1L);
    SET(CURLOPT_LOW_SPEED_TIME, 60L);
    SET(CURLOPT_WRITEFUNCTION, writeBytes);
    SET(CURLOPT_WRITEDATA, (void *)request);
    SET(CURLOPT_NOPROGRESS, 0L);
    SET(CURLOPT_XFERINFOFUNCTION, report);
    SET(CURLOPT_XFERINFODATA, (void *)request);
    if (request->command) SET(CURLOPT_CUSTOMREQUEST, request->command);
    if (request->infoOnly) {
        SET(CURLOPT_NOBODY, 1L);
        SET(CURLOPT_FILETIME, 1L);
    }
    if (request->resumeFrom > 0) SET(CURLOPT_RESUME_FROM_LARGE, (curl_off_t)request->resumeFrom);
#undef SET

    if (set == CURLE_OK) {
        result.code = curl_easy_perform(curl);
        curl_off_t size = -1, modified = -1;
        curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &result.response);
        curl_easy_getinfo(curl, CURLINFO_CONTENT_LENGTH_DOWNLOAD_T, &size);
        curl_easy_getinfo(curl, CURLINFO_FILETIME_T, &modified);
        result.size = size;
        result.modified = modified;
    } else {
        result.code = set;
    }
    if (!result.message[0] && result.code != CURLE_OK) {
        strlcpy(result.message, curl_easy_strerror(result.code), sizeof result.message);
    }
    curl_easy_cleanup(curl);
    return result;
}
