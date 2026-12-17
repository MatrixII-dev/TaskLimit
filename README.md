# TaskLimit
A Windows command-line tool with the same syntax as taskkill. It uses Job Object to strictly limit CPU (default is 1% of the whole machine), combined with CPU affinity, idle priority, EcoQoS, and low IO priority, to push processes down to minimal usage without killing them.
