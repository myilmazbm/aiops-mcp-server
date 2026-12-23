# Passes the output of a test suite through and repeats every failed check as a GitHub
# annotation. The page of the run shows those to everybody, the log needs a sign-in.
#
#   bash run-tests.sh | awk -v suite=NAME -f annotate.awk
#
# A failed check is a line that starts with FAIL, with details in the indented lines after it.

BEGIN { gsub(/:/, "%3A", suite); gsub(/,/, "%2C", suite) }
function report() {
  if (text != "") print "::error title=" suite "::" text
  text = ""
}
function escaped(line) {
  gsub(/%/, "%25", line)
  gsub(/\r/, "%0D", line)
  return line
}
/^FAIL/         { report(); print; text = escaped($0); next }
/^     / && text != "" { print; text = text "%0A" escaped($0); next }
                { report(); print }
END             { report() }
