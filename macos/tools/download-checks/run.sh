#!/bin/zsh
# Starts the test servers on this Mac only, runs the download, PDF and FTP proxy tests, and stops the servers.
#   tools/download-checks/run.sh
here=${0:A:h}; log=$(mktemp)
python3 -u $here/server.py 18761 > $log 2>&1 & web=$!
python3 -u $here/ftp.py 18762 18763 > /dev/null 2>&1 & ftp=$!
trap 'kill $web $ftp; rm -f $log' EXIT
sleep 1
export TEST_RUNNER_SAKER_DOWNLOAD_SERVER=http://127.0.0.1:18761 TEST_RUNNER_SAKER_SLOW_URL=http://127.0.0.1:18761/slow \
    TEST_RUNNER_SAKER_SLOW_SHA=$(head -1 $log) TEST_RUNNER_SAKER_PDF_URL=http://127.0.0.1:18761/a.pdf \
    TEST_RUNNER_SAKER_FTP_PORT=18762 TEST_RUNNER_SAKER_SOCKS_PORT=18763
if [ -n "$SAKER_TEST_COMMAND" ]; then ${(z)SAKER_TEST_COMMAND}; exit; fi
cd $here/../..
suites=(DownloadServerTests DownloadFileTests FTPProxyTests SavedDownloadsTests PDFHelperTests)
xcodebuild test -project Saker.xcodeproj -scheme Saker -destination 'platform=macOS' -only-testing:SakerTests/${^suites}
