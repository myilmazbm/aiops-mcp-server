# Passes the output of "dotnet test" through and repeats every failed test as a GitHub
# annotation. The page of the run shows those to everybody, the log needs a sign-in.
#
#   dotnet test ... --logger "console;verbosity=normal" | awk -v suite=NAME -f annotate.awk
#
# A failed test is a line "  Failed <name> [<time>]", then "  Error Message:" with the text, then
# "  Stack Trace:". GitHub shows only ten annotations for a step. When the set-up fails, every test
# reports the same reason, so a text that was already shown is only counted.

BEGIN { gsub(/:/, "%3A", suite); gsub(/,/, "%2C", suite) }
function escaped(line) {
  gsub(/%/, "%25", line)
  gsub(/\r/, "", line)
  return line
}
function report() {
  if (name != "") {
    if (text in seen) repeated++
    else print "::error title=" suite "::" escaped(name) text
    seen[text] = 1
  }
  name = ""; text = ""; size = 0
}
/^  Failed /                         { report(); print; name = $0; sub(/^  Failed /, "", name); next }
/^  (Error Message|Stack Trace):/    { print; if ($1 == "Stack") report(); next }
/^  (Passed|Skipped) /               { report(); print; next }
name != "" {
  print
  size += length($0)
  if (size <= 3000) text = text "%0A" escaped($0)
  next
}
                                     { print }
END {
  report()
  if (repeated) print "::error title=" suite "::" repeated " more failed for a reason that is already shown"
}
