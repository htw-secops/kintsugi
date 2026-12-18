"""Read cached APT metadata only. Embedded in the agent, with no network or cache update."""
import json
import signal
import sys


def trusted(version, suite):
    # dpkg/status also contributes an entry to the installed version. It is not
    # an archive. A local-only build or competing source cannot prove origin.
    origins = [o for o in version.origins if (o.archive, o.origin, o.site) != ("now", "", "")]
    return bool(origins) and all(
        o.trusted and o.origin == "Ubuntu" and o.label == "Ubuntu"
        and o.archive in (suite, suite + "-security", suite + "-updates")
        and o.component in ("main", "restricted", "universe", "multiverse")
        for o in origins
    )


def evidence(cache, suite):
    sources = {}
    for package in cache:
        installed = package.installed
        if installed is None:
            continue
        key = (installed.source_name, installed.source_version)
        if not key[0] or not key[1] or len(key[0]) > 255 or len(key[1]) > 128:
            raise ValueError("invalid source")
        sources[key] = sources.get(key, True) and trusted(installed, suite)
        if len(sources) > 5000:
            raise ValueError("too many sources")
    return sorted(key for key, verified in sources.items() if verified)


if __name__ == "__main__":
    signal.alarm(15)
    sys.path.append("/usr/lib/python3/dist-packages")
    import apt

    print(json.dumps(evidence(apt.Cache(memonly=True), sys.argv[1])))
