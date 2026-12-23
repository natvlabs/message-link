# Server backup destinations

The server writes backups to a local or mapped path, or directly to an SMB share entered on the server page. It uses
no mounts, host helpers or extra Docker privileges.

## Dependency choice

- The server uses [SMBLibrary 1.5.8.1](https://www.nuget.org/packages/SMBLibrary/1.5.8.1), a portable .NET Standard
  library, rather than another Go helper, which would have meant another process to run and another set of builds to
  package. Upstream revision
  [582635541d2ec0c84eac5f66cbebd41e2d35c7ae](https://github.com/TalAloni/SMBLibrary/commit/582635541d2ec0c84eac5f66cbebd41e2d35c7ae)
  is the commit for that version. The package is pinned in every lock file that includes it. A NuGet audit, transitive
  packages included, found no known vulnerabilities in 1.5.8.1, and upstream's security page listed no published
  advisories. Neither check proves that the library has none.
- The library is used unmodified and linked dynamically under LGPL-3.0-or-later. Its corresponding source archive, the
  LGPL and GPL texts and a replacement notice ship in `licenses/SMBLibrary`, copied from `third_party/SMBLibrary`. The
  archive's SHA-256 is `A75A1CF74D6B1F40203F3011B6C7C2D1A554BAF70E909DE3765B00EA2AE249F8`.
- On Message Link's path the library uses NTLMv2 and SMB 2 or 3 only. It supports SMB3 share and session encryption, and
  SMB1 isn't offered. It has no public setting to require proof from the file server, so `SmbLine` asks for it without
  changing the library, which connects to the line on loopback instead of to the file server. The line sees each message
  before the library does. While signing in it passes one answer for each request and notes a guest or anonymous session.
  Below SMB 3.1.1 it marks signing as required in the file server's first answer, which nothing else depends on, so the
  library signs every request.
- What is verified: after sign-in, the line checks the signature or decryption of every answer itself, with keys derived
  from the session key, and cuts the connection at the first that fails. A machine that doesn't know the account's
  password can't derive those keys. Two kinds of message are not verified:
  - The answers up to and including the last one to the sign-in come before there is a key. Nothing counts as proven
    until the next answer, to the request for the share, and no file is asked for before that.
  - "Still working on it" (`STATUS_PENDING`) is never signed. Outside an encrypted answer it passes once, only for the
    request in flight, and gives the library nothing but permission to send. The library sends a request only after the
    last one was answered or timed out, so at most one is in flight.
- `SmbSession` refuses guests, a file server without proof and DFS roots, and is the only way to reach a share.
- Every SMB 2 server has to support signing. Samba treats `server signing = disabled` as automatic on SMB2, and signs
  its answer to a signed request. So requiring proof needs no setting on the NAS and doesn't require SMB 3.1.1 or
  encryption, which would have excluded older NAS systems. It does exclude guest access.
- NTLMv2 still shows an impostor a response to its challenge, against which it can try passwords offline. Use a long
  password on an account made for backups. A sign-in that wasn't confirmed pauses backups, so it isn't offered again
  every hour. Backup contents are encrypted whether or not SMB encrypts them.
- Each operation has a deadline of two minutes plus its size at 64 KB a second, at most a day more. Upload and
  read-back both count. A listing can take 16 MB on the wire. Sweeping leftovers and pruning old backups get two
  minutes each, however many files there are. What is left waits for the next backup.
- A download stops at the listed size. What is still to come has to fit on the server's own disk with 256 MB to spare,
  before the first byte and again at every 1 MB, so copies that run together are covered too. Two that don't fit
  together can both be refused. A disk that can't say how much room it has is taken to have none. Neither refusal holds
  off the share.
- Looking up the file server's name and connecting to it get eight seconds each, and each SMB response must arrive
  within five. Nothing reconnects in a loop. After a failed check from the server page, the next check waits 30 seconds;
  after a scheduled backup fails, the next attempt waits an hour. When the NAS refuses the credentials or doesn't confirm
  them, automatic access stops, across restarts, until the share's credentials are entered again or pass a Test, so
  repeated attempts cannot lock the NAS account.

## Validation evidence

Windows and Linux .NET clients were tested against a separate Samba 4.24.7 fixture in Fedora 44 under WSL. The fixture
listened on loopback port 14459, required signing and SMB3 encryption, used a synthetic `nobody` account, and kept its
own passdb, configuration and state under `/tmp/message-link-smb-fixture`. No system Samba service was started, and no
real share or configuration was touched.

The `--smb-fixture` run covers:

- probe operations, and refusals of authentication, share, folder and permission
- an encrypted write, then a read-back after a service restart
- a download and a scratch restore with new keys, with every existing integrity check for each store
- retention limited to this install's backups
- the pacing of checks from the server page, daily scheduling, and the hourly retry after a failure
- a real TCP connection cut during upload, which reported failure and left no finished `.msgbackup`
- the authentication pause across a restart, and replacing credentials without losing the destination's backup
  history

`SmbDestinationChecks` runs in the ordinary harness against made-up SMB 2.1 and 3.0 servers on loopback that don't ask
for signing. It covers a guest session, a server that accepts anyone, changed and undecryptable answers, a DFS root, and
the limits on size and time. The Windows client was also run once against four Samba 4.24.7 variants on loopback: 2.0.2,
3.0.2 and 3.1.1 with signing `disabled` and no encryption, and 3.0.2 with encryption required. Each had guest mapping
and a DFS root. The account worked on all four, and the DFS root was refused. The guest was refused on the three without
encryption, and the one that required encryption refused the unknown user itself. In single runs, moving 20 MB up and
back took 8% to 22% longer than before on the three that were timed both ways.

The fixture uses public synthetic credentials and is never part of the ordinary harness run.
`tools/smb-fixture.sh start|stop` manages it. After starting it, run the contract harness built with the solution, with
`--smb-fixture`.

Neither covers a real NAS's credentials and permissions, an unattended nightly run, or a real restore.

## Compatibility and recovery

[Multiple accounts](multiple-accounts.md#backups) introduced protocol 30 and backup v2. SMB preserves both formats.
The protected local file that holds the backup password stores the password and the
time it changed in one atomic write, and older password files still read. After downgrading to a server older than
that file format, set the backup password again before making backups. Existing archives keep the passwords they were
made with.

Other checks cover choosing the same location again, a settings save interrupted after an earlier good backup, the
password surviving a settings failure, and removing a snapshot whose password was wrong. A failure to connect to the
destination is reported differently from a damaged archive. A local destination inside the server's data or keys is
refused, directory links included, and other Docker paths get a warning that they may not persist. The fixture also
runs the local destination checks on Windows and Linux. The general `ServerBackupChecks` suite is not fully portable.
On Linux, its `FinishThatFailsAsync` check cannot prevent a rename by holding a file open with `FileShare.None`, which
blocks a rename only on Windows. Abandoned encrypted snapshots are swept at startup once they are a day old.

## Retention with multiple accounts

The Samba fixture passed on Windows and Linux with an original Messenger account and two added
accounts. It verified the encrypted v2 archive, seven history pages across the accounts, a restore of the account
registry under new keys, the refusal of a wrong identity, and the import of each account into its own slot. Eight
exports, alternately failing and with an account disconnected, ran across service restarts. They kept `LastSuccess`
and every account's retention anchor, kept at most five recent copies plus the complete archive, and removed the
superseded archive once a complete backup succeeded again. These runs used the real remote listing, publishing and
deletion, where earlier tests had only simulated a map of file names.
