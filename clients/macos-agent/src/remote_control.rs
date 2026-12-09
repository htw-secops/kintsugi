//! Remote control: the standing socket that asks this Mac's user for consent, and the session that
//! follows if they give it.
//!
//! # Why this lives in the per-user process
//!
//! macOS is the only one of the three agents where the per-user half holds the fleet identity, and
//! that is exactly what remote control needs: the screen and the keyboard belong to a logged-in
//! GUI session, and the root daemon has neither. On Windows and Linux the per-user process holds no
//! identity and goes through a queue, so remote control there will need a different shape — see the
//! table in CLAUDE.md.
//!
//! A consequence worth stating plainly: **a Mac with nobody logged in is unreachable for remote
//! control**, and correctly so. There is no screen to share and nobody to ask.
//!
//! # Two sockets, and why
//!
//! The *control* socket is standing: opened when this process starts and held for its life, so a
//! session request reaches the user in a second rather than at the next hourly check-in. It carries
//! nothing but session negotiation.
//!
//! A *session* socket is opened per session and carries screen frames and input. Keeping them apart
//! means a frame stream cannot queue up behind a control message, and a session socket dropping
//! mid-call does not cost this host its reachability.
//!
//! Both are `wss://` presenting this agent's own client certificate, on a path nginx gates with an
//! exact-match client-certificate check — so an unenrolled agent cannot open either, and neither
//! can anything that is not this host.
//!
//! # The consent rule
//!
//! Nothing is captured before the person at the keyboard says yes, silence is a refusal, and the
//! session is visible in the menu bar with a way to end it for as long as it runs. Those three
//! together are the whole justification for a feature that otherwise reads as spyware, so none of
//! them is optional and none of them should be made configurable.

use std::collections::VecDeque;
use std::io::{ErrorKind, Read, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use anyhow::{anyhow, Context, Result};
use tungstenite::client::IntoClientRequest;
use tungstenite::stream::MaybeTlsStream;
use tungstenite::{Connector, Message, WebSocket};

use crate::chat_window;
use crate::config::{self, Config};
use crate::dialogs::{self, RemoteControlChoice};
use crate::identity::{self, AgentIdentity};
use crate::input_injection::{self, CGPoint, InputInjector, TypedKey};
use crate::logging;
use crate::remote_protocol::{
    parse_server_message, parse_viewer_input, AgentMessage, ChatMessage, ConsentOutcome, ServerMessage,
    SessionKind, ViewerInput,
};
use crate::remote_shell;
use crate::screen_capture::{self, FrameEncoder, ScreenCapture, DEFAULT_JPEG_QUALITY, DEFAULT_MAX_IMAGE_WIDTH};
use crate::tray_menu;

/// How long the consent dialog stays up.
///
/// Deliberately shorter than the server's own `RemoteControlDefaults.ConsentTimeout` (90s), so the
/// dialog is what gives up and the answer is a reported `TimedOut` rather than the server inferring
/// one from silence. Keep this the smaller of the two if either changes.
const CONSENT_TIMEOUT: Duration = Duration::from_secs(60);

/// How long the control loop waits between reads on an idle socket. Nothing arrives here for hours
/// at a time, so this only bounds how quickly a session request or a queued outbound message is
/// noticed.
const CONTROL_POLL_INTERVAL: Duration = Duration::from_millis(50);

/// How long the control socket may go without a single frame from the server before it is
/// declared dead and reopened.
///
/// The server pings every 30s (`RemoteControlController.KeepAliveInterval`), so a healthy socket is
/// never silent for long; this is three missed pings. It exists because a read that returns
/// `WouldBlock` forever looks exactly like a healthy idle socket, and there is a way for a socket to
/// die that produces nothing else: the network it was opened on going away. This Mac was reached
/// over a VPN, the VPN disconnected, and the kernel went on reporting the socket `ESTABLISHED` —
/// nothing will ever send a RST for a source address that no longer exists — while the server had
/// long since timed it out and marked the host unreachable. The agent logged "socket open" and
/// nothing else for ten hours. A laptop that sleeps and wakes on a different network fails the same
/// way. Keep this comfortably above the server's ping interval; below it a healthy socket reconnects
/// in a loop.
const CONTROL_SILENCE_TIMEOUT: Duration = Duration::from_secs(90);

/// How long a session loop waits for a new frame before going back to check for input. Also the
/// upper bound on input latency, which is why it is small: at 20ms the remote pointer feels
/// attached to the hand moving it.
const FRAME_POLL_INTERVAL: Duration = Duration::from_millis(20);

/// How many keys of a paste (`ViewerInput::TypeText`) are typed per pass of the session loop. The
/// same loop sends the frames, so typing a 4000-character paste in one pass would freeze the
/// picture for as long as that took; a few keys a pass keeps both moving.
const TYPED_KEYS_PER_PASS: usize = 20;

/// One step of a paste being typed — see [`TYPED_KEYS_PER_PASS`].
#[derive(Debug, PartialEq)]
enum Queued {
    /// Let go of everything the viewer's keyboard is holding, before the paste's first key: a
    /// Command still down would turn the paste into shortcuts. Queued rather than done on arrival,
    /// so a ⌘ pressed for a C still waiting behind an earlier paste is not let go before the C.
    Release,
    Key(TypedKey),
    /// Input that arrived while a paste was still being typed, applied in its turn. Applied at once
    /// instead, an Enter pressed after a paste would land before the paste had finished.
    Input(ViewerInput),
}

const CONNECT_TIMEOUT: Duration = Duration::from_secs(15);

/// How long the TLS and WebSocket handshake may take once the TCP connection is up.
///
/// [`CONNECT_TIMEOUT`] bounds the connect and, until this existed, nothing bounded what came after
/// it: the stream is still in blocking mode through `client_tls_with_config`, so a server that
/// accepts the connection and then answers nothing parks this thread in `read` with no deadline of
/// any kind. Nothing upstream rescues it either — nginx gives `location = /api/remote-control` a
/// `proxy_read_timeout` of an hour, deliberately, because a live session is legitimately silent for
/// minutes at a time, and that timeout applies just as happily to a handshake that never finishes.
/// Cleared the moment the handshake is done, since `set_nonblocking` governs every read after it.
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(20);

/// Reconnect backoff for the control socket. The ceiling is a minute because a host that cannot
/// reach the server is a host nobody can connect to anyway, and hammering a server that is down is
/// what turns one outage into two.
const INITIAL_RECONNECT_BACKOFF: Duration = Duration::from_secs(5);
const MAX_RECONNECT_BACKOFF: Duration = Duration::from_secs(60);

/// How long the session thread waits for its consent answer to actually reach the wire before it
/// opens the session socket.
///
/// This closes a real race rather than smoothing it over. Consent travels on the control socket,
/// which the loop drains on its own tick, so without this the session socket can arrive at the
/// relay *before* the grant that authorises it — and the relay refuses a session it has not seen
/// granted. Retrying the connection would not help: the server accepts the WebSocket upgrade and
/// only then checks, so a refusal is a close frame on a handshake that already succeeded, which
/// tungstenite reports as a perfectly good connection. Waiting for the flush is what makes the
/// ordering true instead of likely.
const CONSENT_FLUSH_TIMEOUT: Duration = Duration::from_secs(5);

/// A retry for the ordinary case of a connection that failed to establish — a moment of packet
/// loss, a proxy restarting. Deliberately *not* the fix for the consent race; see above.
///
/// The per-attempt timeout is shorter than [`CONNECT_TIMEOUT`], and the difference is the point.
/// The control socket can afford to wait, because a failure there costs a log line and a backoff
/// before it tries again — which is exactly what made one fleet's flaky link invisible for months:
/// a host whose SYNs to the server are intermittently blackholed reconnects its control socket a
/// few seconds later and looks perfectly healthy, while a session socket, having had one attempt,
/// reports "could not connect" and loses the session. A blackholed SYN is not answered by waiting
/// longer, it is answered by a fresh connection, so this budget buys attempts rather than patience.
const SESSION_CONNECT_TIMEOUT: Duration = Duration::from_secs(7);
const SESSION_CONNECT_ATTEMPTS: u32 = 3;
const SESSION_CONNECT_RETRY_DELAY: Duration = Duration::from_millis(300);

/// The server's own deadline for pairing the two sockets of a session
/// (`RemoteControlSessionBroker.RemoteControlPairingTimeout`).
///
/// Never consulted at runtime — it is here so the test below can hold every wait this agent makes
/// before its socket arrives inside it. An agent still retrying when the server gives up reports
/// nothing at all, and the administrator is told "the other end never connected", which names
/// neither the host nor the reason.
#[cfg(test)]
const SERVER_PAIRING_TIMEOUT: Duration = Duration::from_secs(30);

pub(crate) type Socket = WebSocket<MaybeTlsStream<TcpStream>>;

/// One message for the control loop to send, and optionally a way to be told once it has actually
/// gone. Only the consent answer asks — see [`CONSENT_FLUSH_TIMEOUT`].
struct Outbound {
    message: AgentMessage,
    flushed: Option<Sender<()>>,
}

/// The session currently running, if any — shared between the control loop (which learns from the
/// server that a session should stop) and the session thread (which is the only thing that can
/// stop it).
#[derive(Clone, Default)]
struct ActiveSession {
    inner: Arc<Mutex<Option<ActiveSessionState>>>,
}

struct ActiveSessionState {
    session_id: String,
    stop: Arc<AtomicBool>,
}

impl ActiveSession {
    fn begin(&self, session_id: &str) -> Arc<AtomicBool> {
        let stop = Arc::new(AtomicBool::new(false));

        if let Ok(mut held) = self.inner.lock() {
            *held = Some(ActiveSessionState { session_id: session_id.to_string(), stop: stop.clone() });
        }

        stop
    }

    fn end(&self, session_id: &str) {
        if let Ok(mut held) = self.inner.lock() {
            if held.as_ref().is_some_and(|state| state.session_id == session_id) {
                *held = None;
            }
        }
    }

    /// Asks the named session to stop. Ignores an id that is not the running one, so a stale
    /// instruction about a finished session cannot cut a newer one short.
    fn request_stop(&self, session_id: &str) {
        if let Ok(held) = self.inner.lock() {
            if let Some(state) = held.as_ref() {
                if state.session_id == session_id {
                    state.stop.store(true, Ordering::SeqCst);
                }
            }
        }
    }

    fn is_running(&self) -> bool {
        self.inner.lock().is_ok_and(|held| held.is_some())
    }
}

/// Holds the control socket open for the life of this process, reconnecting when it drops.
///
/// Never returns. Intended to be given a thread of its own by `run_ui_agent`.
pub fn run(serial_number: String, end_session_requested: Arc<AtomicBool>) {
    let active = ActiveSession::default();
    let mut backoff = INITIAL_RECONNECT_BACKOFF;

    loop {
        // Re-read from disk every attempt rather than taking an identity once. This process is
        // long-running and starts before the root daemon has necessarily enrolled — the scheduler
        // thread has the same arrangement, and for the same reason.
        let Some(identity) = identity::load(&config::identity_dir()) else {
            logging::warn("remote control is unavailable until the root daemon has enrolled an identity");
            std::thread::sleep(backoff);
            backoff = (backoff * 2).min(MAX_RECONNECT_BACKOFF);
            continue;
        };

        // The address is re-read too: a check-in that moves this agent to another of the server's addresses
        // (`api_address`) rewrites config.toml, and the next connection should follow it.
        let config = Config::load();
        match hold_control_socket(&config, &serial_number, &identity, &active, &end_session_requested) {
            Ok(()) => {
                logging::info("the remote control socket was closed by the server; reconnecting");
                backoff = INITIAL_RECONNECT_BACKOFF;
            }
            Err(err) => {
                // {err:#} for the cause chain, the same reason main.rs's post_with_retry does it:
                // reqwest and tungstenite both report every connection failure with an identical
                // outermost message, and "invalid peer certificate: UnknownIssuer" lives in the
                // chain.
                logging::warn(&format!("the remote control socket failed: {err:#}"));
            }
        }

        std::thread::sleep(backoff);
        backoff = (backoff * 2).min(MAX_RECONNECT_BACKOFF);
    }
}

/// Opens the control socket and services it until it closes.
fn hold_control_socket(
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    active: &ActiveSession,
    end_session_requested: &Arc<AtomicBool>,
) -> Result<()> {
    let url = config.remote_control_url(serial_number, None);
    let mut socket = connect(&url, identity, CONNECT_TIMEOUT)?;
    set_nonblocking(&socket)?;

    logging::info(&format!("remote control socket open to {url}"));

    // Outbound messages originate on session threads (the consent answer, a session ending), and a
    // WebSocket has one owner. The queue is what keeps those threads off this socket.
    let (outbound_tx, outbound_rx) = mpsc::channel::<Outbound>();

    queue(
        &mut socket,
        &AgentMessage::Hello {
            agent_version: env!("CARGO_PKG_VERSION").to_string(),
            console_user: std::env::var("USER").ok(),
        },
    )?;

    // Whoever is waiting to hear that their message reached the wire. Signalled only after a
    // *complete* flush, since a partial one means some of it is still buffered here.
    let mut awaiting_flush: Vec<Sender<()>> = Vec::new();

    // The last time anything at all arrived from the server — a message or its keep-alive ping.
    // See `CONTROL_SILENCE_TIMEOUT` for why a silent socket has to be treated as a dead one.
    let mut last_heard = Instant::now();

    loop {
        // 1. Anything the server has to say.
        match read_control_message(&mut socket)? {
            ControlRead::Message(text) => {
                last_heard = Instant::now();
                handle_server_message(&text, config, serial_number, identity, active, &outbound_tx, end_session_requested);
            }
            ControlRead::KeepAlive => last_heard = Instant::now(),
            ControlRead::Closed => return Ok(()),
            ControlRead::Idle => {
                if last_heard.elapsed() > CONTROL_SILENCE_TIMEOUT {
                    return Err(anyhow!(
                        "nothing heard from the server for {}s; treating the control socket as dead",
                        last_heard.elapsed().as_secs()
                    ));
                }
            }
        }

        // 2. Anything a session thread wants said.
        drain_outbound(&mut socket, &outbound_rx, &mut awaiting_flush)?;

        // 3. Push it, and anything tungstenite still had buffered from a previous iteration —
        //    including the pong it queues in answer to the server's keep-alive ping, which is what
        //    stops nginx and any stateful firewall in between treating this socket as dead.
        if flush(&mut socket)? {
            for waiting in awaiting_flush.drain(..) {
                // The receiver has given up if this fails, which only happens on the timeout path.
                let _ = waiting.send(());
            }
        }

        // 4. The menu bar popup's "End remote session", which is not addressed to any particular
        //    session — see `tray_menu::act` on why it is a flag.
        if end_session_requested.swap(false, Ordering::SeqCst) {
            stop_running_session(active);
        }

        std::thread::sleep(CONTROL_POLL_INTERVAL);
    }
}

enum ControlRead {
    Message(String),
    /// A ping, a pong or anything else that is not a message but proves the server is still there.
    KeepAlive,
    Closed,
    Idle,
}

fn read_control_message(socket: &mut Socket) -> Result<ControlRead> {
    match socket.read() {
        Ok(Message::Text(text)) => Ok(ControlRead::Message(text.to_string())),
        Ok(Message::Close(_)) => Ok(ControlRead::Closed),
        // Ping/Pong are answered inside tungstenite but still handed back here, which is what the
        // silence watchdog listens for. A binary message on this socket is not part of the protocol
        // and is ignored rather than treated as a fault — but it still counts as the server talking.
        Ok(_) => Ok(ControlRead::KeepAlive),
        Err(err) if is_would_block(&err) => Ok(ControlRead::Idle),
        Err(tungstenite::Error::ConnectionClosed) | Err(tungstenite::Error::AlreadyClosed) => Ok(ControlRead::Closed),
        Err(err) => Err(anyhow!(err).context("reading from the remote control socket")),
    }
}

fn drain_outbound(socket: &mut Socket, outbound: &Receiver<Outbound>, awaiting_flush: &mut Vec<Sender<()>>) -> Result<()> {
    while let Ok(outbound) = outbound.try_recv() {
        queue(socket, &outbound.message)?;
        if let Some(flushed) = outbound.flushed {
            awaiting_flush.push(flushed);
        }
    }

    Ok(())
}

fn stop_running_session(active: &ActiveSession) {
    if let Ok(held) = active.inner.lock() {
        if let Some(state) = held.as_ref() {
            logging::info("ending the remote control session at the host user's request");
            state.stop.store(true, Ordering::SeqCst);
        }
    }
}

fn handle_server_message(
    text: &str,
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    active: &ActiveSession,
    outbound: &Sender<Outbound>,
    end_session_requested: &Arc<AtomicBool>,
) {
    let message = match parse_server_message(text) {
        Ok(Some(message)) => message,
        Ok(None) => {
            // A newer server mentioning something this build does not know about. Logged and
            // ignored, the same way the server treats an unrecognised message from an agent.
            logging::info("ignoring an unrecognised remote control message from the server");
            return;
        }
        Err(err) => {
            logging::warn(&format!("could not read a remote control message from the server: {err}"));
            return;
        }
    };

    match message {
        ServerMessage::SessionRequested { session_id, kind, requested_by, consent_timeout_seconds } => {
            // A kind this build has never heard of. Answered rather than ignored, so the
            // administrator is told at once instead of watching a dialog that is never coming time
            // out ninety seconds later.
            if kind == SessionKind::Unknown {
                logging::warn("refusing a remote session of a kind this agent does not implement");
                let _ = outbound.send(Outbound {
                    message: AgentMessage::Consent { session_id, outcome: ConsentOutcome::Unavailable },
                    flushed: None,
                });
                return;
            }

            if active.is_running() {
                // The server allows one session per host, so this should not happen; if it does,
                // refusing is the answer that cannot go wrong. Reported as Denied rather than
                // silently dropped, so the requesting administrator gets an answer.
                logging::warn("refusing a remote control request: a session is already running");
                let _ = outbound.send(Outbound {
                    message: AgentMessage::Consent { session_id, outcome: ConsentOutcome::Denied },
                    flushed: None,
                });
                return;
            }

            let stop = active.begin(&session_id);

            // A thread of its own, because everything below it blocks: the consent dialog is an
            // osascript subprocess and the session that follows runs for as long as somebody is
            // watching. The control socket has to stay readable throughout.
            let config = config.clone();
            let serial_number = serial_number.to_string();
            let identity = identity.clone();
            let active = active.clone();
            let outbound = outbound.clone();
            let end_session_requested = end_session_requested.clone();

            std::thread::spawn(move || {
                // Any click that arrived before this session existed belongs to the last one.
                end_session_requested.store(false, Ordering::SeqCst);

                let outcome = match kind {
                    SessionKind::Shell => hand_shell_session_to_root(&session_id, &outbound),
                    // Unknown is answered above and never reaches this thread.
                    _ => negotiate_and_run_session(
                        &config,
                        &serial_number,
                        &identity,
                        &session_id,
                        &requested_by,
                        consent_timeout_seconds,
                        &stop,
                        &outbound,
                    ),
                };

                if let Err(err) = outcome {
                    logging::warn(&format!("remote control session {session_id} failed: {err:#}"));
                    let _ = outbound.send(Outbound {
                        message: AgentMessage::SessionEnded {
                            session_id: session_id.clone(),
                            reason: format!("{err:#}"),
                        },
                        flushed: None,
                    });
                }

                // Queued before `active.end` frees the slot: after it, the next session can start
                // and queue its own `begin_session`, which this would then tear down.
                chat_window::end_session();
                active.end(&session_id);
                tray_menu::report_remote_session(None);
            });
        }

        ServerMessage::SessionEnded { session_id, reason } => {
            logging::info(&format!("the server ended remote control session {session_id}: {reason}"));
            active.request_stop(&session_id);
        }
    }
}

/// Asks the user, and runs the session if they agree.
#[allow(clippy::too_many_arguments)]
fn negotiate_and_run_session(
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    session_id: &str,
    requested_by: &str,
    consent_timeout_seconds: u64,
    stop: &Arc<AtomicBool>,
    outbound: &Sender<Outbound>,
) -> Result<()> {
    // Asked for before the dialog, not after: on a Mac without an MDM PPPC profile this is the one
    // permission macOS will actually grant from a prompt, and getting it out of the way first means
    // the consent dialog can describe a session that will work. Already-granted hosts see nothing.
    if !screen_capture::has_screen_recording_permission() {
        logging::info("requesting the Screen Recording permission before asking the console user");
        screen_capture::request_screen_recording_permission();
    }

    let restrictions = describe_restrictions();
    let timeout = CONSENT_TIMEOUT.as_secs().min(consent_timeout_seconds.max(1));

    let choice = dialogs::confirm_remote_control(requested_by, &restrictions, timeout)
        .context("could not ask the console user for consent")?;

    let outcome = match choice {
        RemoteControlChoice::Allow => ConsentOutcome::Granted,
        RemoteControlChoice::Deny => ConsentOutcome::Denied,
        RemoteControlChoice::TimedOut => ConsentOutcome::TimedOut,
    };

    let (flushed_tx, flushed_rx) = mpsc::channel();
    outbound
        .send(Outbound {
            message: AgentMessage::Consent { session_id: session_id.to_string(), outcome },
            flushed: Some(flushed_tx),
        })
        .map_err(|_| anyhow!("the control socket closed before the consent answer could be sent"))?;

    if outcome != ConsentOutcome::Granted {
        return Ok(());
    }

    // Waited for, not assumed: the relay refuses a session socket for a grant it has not seen yet,
    // and refuses it *after* accepting the upgrade — so the agent would read a healthy connection
    // that immediately closes, with nothing to retry against. See CONSENT_FLUSH_TIMEOUT.
    if flushed_rx.recv_timeout(CONSENT_FLUSH_TIMEOUT).is_err() {
        // Proceeding anyway. The grant may still be in flight, in which case the session socket is
        // refused and the administrator is told the session ended — which is a better outcome than
        // refusing a session the user has just agreed to.
        logging::warn("the consent answer has not reached the server yet; opening the session socket regardless");
    }

    run_session(config, serial_number, identity, session_id, requested_by, stop, outbound)
}

/// Answers the server's shell request and asks the root daemon to do the rest.
///
/// # Why root, and why not here
///
/// The other two agents run a shell as the account that already holds this host's identity — root
/// on Linux, SYSTEM on Windows. On macOS that account is the LaunchDaemon, and this is the per-user
/// process. Running the shell *here* would work, and would give a shell as the logged-in user
/// inside their own login session, opened without asking them — which is both weaker than the other
/// two and a good deal harder to justify. So the shell is root's here too, and this function is the
/// whole of what the per-user half does for it: answer, flush, drop a request, stop. See
/// `remote_shell`, which owns both ends of that handoff.
///
/// The consent answer is flushed **before** the request is written, and that ordering is the same
/// race the granted path waits out. The relay refuses a media socket for an answer it has not seen
/// and refuses it *after* accepting the upgrade, so the root daemon would read a healthy connection
/// that immediately closes. Flushing first makes the ordering true rather than likely, and is why
/// `remote_shell` needs no connect retry of its own.
///
/// Nothing is reported to the menu bar, and that is deliberate rather than an omission. A root
/// shell is not a session inside anybody's desktop, the Linux and Windows shells announce nothing
/// either, and a notice this process raised it could not reliably clear — the session it would be
/// describing runs in a different process, on a socket this one cannot see.
fn hand_shell_session_to_root(session_id: &str, outbound: &Sender<Outbound>) -> Result<()> {
    let (flushed_tx, flushed_rx) = mpsc::channel();
    outbound
        .send(Outbound {
            message: AgentMessage::Consent {
                session_id: session_id.to_string(),
                outcome: ConsentOutcome::NotRequired,
            },
            flushed: Some(flushed_tx),
        })
        .map_err(|_| anyhow!("the control socket closed before the shell session could be answered"))?;

    if flushed_rx.recv_timeout(CONSENT_FLUSH_TIMEOUT).is_err() {
        logging::warn("the shell session answer has not reached the server yet; asking root for a shell regardless");
    }

    // Reported as `Unavailable` rather than left to time out: a Mac that cannot write the request is
    // a Mac where no shell is coming, and the administrator should hear that now.
    if let Err(err) = remote_shell::request(session_id) {
        logging::warn(&format!("could not ask the root daemon for a shell: {err:#}"));
        let _ = outbound.send(Outbound {
            message: AgentMessage::Consent {
                session_id: session_id.to_string(),
                outcome: ConsentOutcome::Unavailable,
            },
            flushed: None,
        });
    }

    Ok(())
}

/// What this session will not be able to do, in words the person deciding can act on.
///
/// Said up front rather than discovered mid-call. Both permissions fail *quietly* — capture without
/// Screen Recording produces a desktop with no windows in it, and `CGEventPost` without
/// Accessibility is dropped with no error at all — so without this the session looks broken rather
/// than unpermitted.
fn describe_restrictions() -> Vec<String> {
    let mut restrictions = Vec::new();

    if !screen_capture::has_screen_recording_permission() {
        restrictions.push(
            "Your screen cannot be shared: this agent has not been granted Screen Recording."
                .to_string(),
        );
    }

    if !input_injection::has_accessibility_permission() {
        restrictions.push(
            "Keyboard and mouse control will not work: this agent has not been granted Accessibility."
                .to_string(),
        );
    }

    restrictions
}

/// Captures, streams, and injects until somebody stops it.
fn run_session(
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    session_id: &str,
    requested_by: &str,
    stop: &Arc<AtomicBool>,
    outbound: &Sender<Outbound>,
) -> Result<()> {
    // `None`: whichever display this Mac considers main. The viewer picks a different one later by
    // echoing back a `DisplayOption::id`, which is what `switch_display` below acts on.
    let mut capture = ScreenCapture::start(DEFAULT_MAX_IMAGE_WIDTH, None)
        .context("could not start capturing this Mac's screen")?;

    let mut socket = connect_session_socket(config, serial_number, identity, session_id)?;
    set_nonblocking(&socket)?;

    // Only now does anything appear in the menu bar, because only now is anything actually being
    // watched. The counterpart `report_remote_session(None)` is in the spawning thread's own
    // cleanup, so it runs even if this function returns an error.
    tray_menu::report_remote_session(Some(requested_by.to_string()));
    logging::info(&format!("remote control session {session_id} started for {requested_by}"));

    // The user's side of the support chat. The window belongs to the main thread (see
    // chat_window); what they type comes back here and is sent from this loop, because the socket
    // has one owner. Torn down beside the menu bar block, in the spawning thread's cleanup.
    let (chat_tx, chat_rx) = mpsc::channel::<String>();
    chat_window::begin_session(requested_by.to_string(), chat_tx);

    // A paste waiting to be typed, and any input that arrived behind it — see TYPED_KEYS_PER_PASS.
    // Dies with the session.
    let mut typing: VecDeque<Queued> = VecDeque::new();

    // The viewer needs the geometry before the first tile, or it has nothing to draw into and no
    // way to convert a click back into a screen position. It carries the display list too, which is
    // what puts the picker in front of the administrator.
    // Queued rather than `send`, for the same reason as the control socket: this one is non-blocking
    // too, and a WouldBlock here would abandon a session before its first frame.
    announce_display(&mut socket, &capture).context("could not send the display geometry to the viewer")?;

    // None when Accessibility is missing. The session still runs — the administrator can see the
    // screen, which is most of what a support call needs — and the dialog already said so.
    let mut injector = InputInjector::new(CGPoint {
        x: capture.geometry.origin_x,
        y: capture.geometry.origin_y,
    });
    if injector.is_none() {
        logging::warn("remote input is unavailable: could not create a CoreGraphics event source");
    }

    let mut encoder = FrameEncoder::new(DEFAULT_JPEG_QUALITY);
    let mut pending_flush = false;
    let started = Instant::now();

    // Counted so the log can distinguish the three ways a viewer sees nothing: ScreenCaptureKit
    // delivered no frame (a permission or stream fault — frames_captured stays 0), frames arrived
    // but nothing left this process (tiles_sent stays 0), or everything was sent and the fault is
    // downstream. Without these all three read as "session started, session ended".
    let mut frames_captured: u64 = 0;
    let mut tiles_sent: u64 = 0;
    let mut bytes_sent: u64 = 0;

    let reason = 'session: loop {
        if stop.load(Ordering::SeqCst) {
            break "the session was ended on the host".to_string();
        }

        let mut requested_display = None;

        match pump_input(&mut socket, injector.as_mut(), &mut encoder, &mut requested_display, &mut typing) {
            Ok(true) => {}
            Ok(false) => break "the viewer disconnected".to_string(),
            Err(err) => break format!("{err:#}"),
        }

        if let Some(id) = requested_display {
            // The rest of a paste belongs to whatever had focus on the display being left.
            typing.clear();

            // A failed switch is reported and the session carries on watching where it was. Ending
            // it instead would cost the administrator a granted session — and another dialog in
            // front of the host's user — over a monitor that was unplugged a second ago.
            match switch_display(&mut socket, &mut capture, injector.as_mut(), &mut encoder, id) {
                Ok(()) => {}
                Err(err) => {
                    logging::warn(&format!(
                        "remote control session {session_id}: could not switch to display {id}: {err:#}"
                    ));
                }
            }
        }

        if let Some(injector) = injector.as_mut() {
            for queued in typing.drain(..typing.len().min(TYPED_KEYS_PER_PASS)) {
                match queued {
                    Queued::Release => injector.release_all(),
                    Queued::Key(key) => injector.type_key(key),
                    Queued::Input(input) => injector.apply(&input),
                }
            }
        }

        for text in chat_rx.try_iter() {
            if let Err(err) = send_chat(&mut socket, &text) {
                break 'session format!("{err:#}");
            }
        }

        if pending_flush {
            // The socket is not draining as fast as the screen is changing. Frames keep arriving
            // into the capture slot and keep overwriting each other, so nothing accumulates —
            // the remote end sees a lower frame rate rather than a growing delay.
            std::thread::sleep(FRAME_POLL_INTERVAL);
        } else if let Some(frame) = capture.next_frame(FRAME_POLL_INTERVAL) {
            frames_captured += 1;
            if frames_captured == 1 {
                logging::info(&format!(
                    "remote control session {session_id}: first frame captured after {}ms ({}x{})",
                    started.elapsed().as_millis(),
                    frame.width,
                    frame.height
                ));
            }

            for tile in encoder.encode_changes(&frame) {
                tiles_sent += 1;
                bytes_sent += tile.len() as u64;
                // Labelled, because breaking the inner loop alone would discard the error and go
                // straight back to capturing for a socket that is no longer there. A WouldBlock is
                // not that error — see `write_queued` — and `pending_flush` below is what then
                // holds capture until the socket has caught up.
                if let Err(err) = write_queued(&mut socket, Message::Binary(tile.into())) {
                    break 'session format!("{err:#}");
                }
            }
        }

        match flush(&mut socket) {
            Ok(flushed) => pending_flush = !flushed,
            Err(err) => break format!("{err:#}"),
        }
    };

    if frames_captured == 0 {
        logging::warn(&format!(
            "remote control session {session_id}: ScreenCaptureKit delivered no frames at all in {}s",
            started.elapsed().as_secs()
        ));
    }

    // Explicitly, before anything else unwinds: a session that ended while the remote user happened
    // to be holding Command must not leave this Mac's own owner with Command stuck down. `Drop`
    // does this too, as a backstop for a panic.
    if let Some(injector) = injector.as_mut() {
        injector.release_all();
    }

    capture.stop();
    let _ = socket.close(None);

    logging::info(&format!(
        "remote control session {session_id} ended after {}s: {reason} \
         (frames captured: {frames_captured}, tiles sent: {tiles_sent}, bytes sent: {bytes_sent})",
        started.elapsed().as_secs()
    ));

    let _ = outbound.send(Outbound {
        message: AgentMessage::SessionEnded { session_id: session_id.to_string(), reason },
        flushed: None,
    });

    Ok(())
}

/// Tells the viewer what it is looking at: the geometry, and every display it could ask for instead.
///
/// Sent before the first tile and again after every switch. **Resending the whole message is what
/// makes a switch visible to the viewer**, and it has to be, because the *size* is frequently
/// unchanged across one — two identical monitors is the ordinary office desk — so the active
/// display's id is the only field that moved.
fn announce_display(socket: &mut Socket, capture: &ScreenCapture) -> Result<()> {
    let info = capture
        .geometry
        .to_display_info()
        .showing(capture.displays(), capture.active_display_id());

    let json = serde_json::to_string(&info).context("could not describe the display")?;
    write_queued(socket, Message::text(json))
}

/// Sends one of the host user's chat messages to the viewer.
fn send_chat(socket: &mut Socket, text: &str) -> Result<()> {
    let json = serde_json::to_string(&ChatMessage::new(text)).context("could not serialise a chat message")?;
    write_queued(socket, Message::text(json))
}

/// Moves a running session onto another of this Mac's displays.
///
/// Four things happen in an order that matters. The new capture starts **before** the old one is
/// dropped, so a display that has been unplugged since the picker was drawn leaves the session
/// watching where it was rather than watching nothing. Everything the remote end is holding is
/// released, because a modifier held down across a switch would otherwise stay down with nothing
/// on either screen to explain it. The injector is moved onto the new display's origin, since every
/// coordinate the viewer sends is relative to whichever display it is looking at. And the encoder is
/// told to send a whole frame — see [`FrameEncoder::force_full_frame`] for why the geometry check
/// inside it is not enough.
fn switch_display(
    socket: &mut Socket,
    capture: &mut ScreenCapture,
    injector: Option<&mut InputInjector>,
    encoder: &mut FrameEncoder,
    display_id: u32,
) -> Result<()> {
    if display_id == capture.active_display_id() {
        return Ok(());
    }

    let next = ScreenCapture::start(DEFAULT_MAX_IMAGE_WIDTH, Some(display_id))
        .with_context(|| format!("could not start capturing display {display_id}"))?;

    if let Some(injector) = injector {
        injector.release_all();
        injector.set_origin(CGPoint { x: next.geometry.origin_x, y: next.geometry.origin_y });
    }

    // Dropped rather than stopped by hand: `ScreenCapture::drop` stops the stream, and doing both
    // would ask ScreenCaptureKit to stop one it has already been told to stop.
    drop(std::mem::replace(capture, next));

    encoder.force_full_frame();
    announce_display(socket, capture)?;

    logging::info(&format!("remote control switched to display {display_id}"));
    Ok(())
}

/// Reads and applies everything the viewer has sent. `Ok(false)` means it hung up.
///
/// `requested_display` collects a display switch for the caller instead of acting on it here,
/// because switching means replacing the capture — which this function does not own. Last one wins
/// if several arrive in one drain, which is what somebody clicking twice through a picker means.
/// `typing` collects a paste for the caller to type a few keys at a time, for the same kind of
/// reason: this function returns once the socket is drained, and typing is not something to finish
/// before then.
fn pump_input(
    socket: &mut Socket,
    mut injector: Option<&mut InputInjector>,
    encoder: &mut FrameEncoder,
    requested_display: &mut Option<u32>,
    typing: &mut VecDeque<Queued>,
) -> Result<bool> {
    loop {
        match socket.read() {
            Ok(Message::Text(text)) => {
                if let Some(input) = parse_viewer_input(&text) {
                    match input {
                        // Handled here rather than in the injector, because it is about pictures
                        // rather than input — and changing it forces a full frame, which only the
                        // encoder can do.
                        ViewerInput::Quality { jpeg_quality, .. } => {
                            if let Some(quality) = jpeg_quality {
                                encoder.set_quality(quality);
                            }
                        }
                        ViewerInput::SelectDisplay { id } => *requested_display = Some(id),
                        ViewerInput::Chat { text } => chat_window::administrator_said(text),
                        // Ignored without Accessibility, like every other key: the consent dialog
                        // already said keyboard control would not work.
                        ViewerInput::TypeText { text } => {
                            if injector.is_some() {
                                queue_paste(typing, &text);
                            }
                        }
                        other => {
                            if let Some(injector) = injector.as_mut() {
                                // Behind a paste still being typed, so it lands where it was sent.
                                if typing.is_empty() {
                                    injector.apply(&other);
                                } else {
                                    typing.push_back(Queued::Input(other));
                                }
                            }
                        }
                    }
                }
            }
            Ok(Message::Close(_)) => return Ok(false),
            Ok(_) => {}
            Err(err) if is_would_block(&err) => return Ok(true),
            Err(tungstenite::Error::ConnectionClosed) | Err(tungstenite::Error::AlreadyClosed) => return Ok(false),
            Err(err) => return Err(anyhow!(err).context("reading from the remote control session socket")),
        }
    }
}

/// Queues a paste behind whatever is already waiting: a release of anything held, then its keys.
fn queue_paste(typing: &mut VecDeque<Queued>, text: &str) {
    typing.push_back(Queued::Release);
    typing.extend(input_injection::keys_for_text(text).into_iter().map(Queued::Key));
}

/// Opens the session socket, retrying a connect that failed to establish — see
/// [`SESSION_CONNECT_ATTEMPTS`].
pub(crate) fn connect_session_socket(
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    session_id: &str,
) -> Result<Socket> {
    let url = config.remote_control_url(serial_number, Some(session_id));
    let mut last_error = None;

    for attempt in 1..=SESSION_CONNECT_ATTEMPTS {
        match connect(&url, identity, SESSION_CONNECT_TIMEOUT) {
            Ok(socket) => return Ok(socket),
            Err(err) => {
                logging::warn(&format!(
                    "attempt {attempt}/{SESSION_CONNECT_ATTEMPTS} to open the remote control session socket failed: {err:#}"
                ));
                last_error = Some(err);
            }
        }

        if attempt < SESSION_CONNECT_ATTEMPTS {
            std::thread::sleep(SESSION_CONNECT_RETRY_DELAY);
        }
    }

    Err(last_error.unwrap_or_else(|| anyhow!("could not open the remote control session socket")))
}

/// Opens one `wss://` socket presenting this agent's client certificate.
pub(crate) fn connect(url: &str, identity: &AgentIdentity, connect_timeout: Duration) -> Result<Socket> {
    let tls = identity::to_rustls_client_config(identity)?;
    let request = url
        .into_client_request()
        .with_context(|| format!("{url} is not a usable WebSocket address"))?;

    let uri = request.uri().clone();
    let host = uri.host().context("the remote control address names no host")?;
    let port = uri.port_u16().unwrap_or(match uri.scheme_str() {
        Some("wss") => 443,
        _ => 80,
    });

    // Connected by hand rather than through tungstenite's own `connect`, for two reasons: this is
    // where the connect timeout can be bounded (a host behind a black-holing firewall would
    // otherwise block this thread until the OS gave up, which can be minutes), and
    // `client_tls_with_config` is the only entry point that accepts a rustls configuration carrying
    // a client certificate.
    let stream = connect_tcp(host, port, connect_timeout)?;

    // Which address this actually reached. Logged because the URL alone does not say, and on a name
    // that resolves to more than one address — or resolves differently over time — that is the
    // difference between "the server is unreachable" and "this host drew the address it cannot get
    // to". Working that out from the outside cost a support call.
    if let Ok(peer) = stream.peer_addr() {
        logging::info(&format!("connected to {host} at {peer}"));
    }

    // Nagle off: this connection sends small messages that matter immediately — a keystroke, a
    // tile — and coalescing them into fuller packets trades exactly the latency a remote session is
    // judged on.
    let _ = stream.set_nodelay(true);

    // The handshake is the only blocking read this socket ever does — see `HANDSHAKE_TIMEOUT`,
    // which is what keeps a server that answers nothing from owning this thread for good.
    let _ = stream.set_read_timeout(Some(HANDSHAKE_TIMEOUT));
    let _ = stream.set_write_timeout(Some(HANDSHAKE_TIMEOUT));

    let (socket, _response) = tungstenite::client_tls_with_config(request, stream, None, Some(Connector::Rustls(tls)))
        .map_err(|err| anyhow!("{err}"))
        .with_context(|| format!("the WebSocket handshake with {url} failed"))?;

    clear_handshake_timeouts(&socket);

    Ok(socket)
}

/// Lifts the handshake deadline now that the socket is up.
///
/// `set_nonblocking` is what governs reads from here, and on every platform here it takes precedence
/// over `SO_RCVTIMEO` anyway — but a timeout left set is a second, invisible deadline on a socket
/// that is meant to be idle for hours, and the next reader of this file should not have to work out
/// which of the two wins.
fn clear_handshake_timeouts(socket: &Socket) {
    let stream = match socket.get_ref() {
        MaybeTlsStream::Plain(stream) => Some(stream),
        MaybeTlsStream::Rustls(stream) => Some(&stream.sock),
        _ => None,
    };

    if let Some(stream) = stream {
        let _ = stream.set_read_timeout(None);
        let _ = stream.set_write_timeout(None);
    }
}

/// Connects to the first address of `host` that answers, trying each one the resolver returns.
///
/// Every address, not the first — the same thing `TcpStream::connect` and the check-in's HTTP client
/// do, and the reason a host whose check-ins were fine could still not open a session. A name that
/// resolves to a public address and a private one (split-horizon DNS, or a resolver that knows both)
/// hands them back in rotating order; from inside the network the public one is often unreachable
/// without hairpin NAT. Taking only the first meant the control socket connected whenever it drew
/// the private address, and the session socket timed out whenever it drew the other — a session that
/// consented and then "could not connect", on a host that was plainly reachable.
fn connect_tcp(host: &str, port: u16, timeout: Duration) -> Result<TcpStream> {
    let addresses: Vec<_> = (host, port)
        .to_socket_addrs()
        .with_context(|| format!("could not resolve {host}"))?
        .collect();
    if addresses.is_empty() {
        return Err(anyhow!("{host} resolved to no addresses"));
    }

    let mut failures = Vec::with_capacity(addresses.len());
    for address in &addresses {
        match TcpStream::connect_timeout(address, timeout) {
            Ok(stream) => return Ok(stream),
            Err(err) => failures.push(format!("{address}: {err}")),
        }
    }

    Err(anyhow!("could not connect to {host} at any of its addresses ({})", failures.join("; ")))
}

/// Puts the socket into non-blocking mode.
///
/// Both loops here have to read and write on one socket from one thread — a WebSocket has a single
/// owner, and blocking on a read would mean frames stopped whenever the viewer was quiet, which is
/// most of the time. Non-blocking plus a short sleep is what lets one thread do both.
pub(crate) fn set_nonblocking(socket: &Socket) -> Result<()> {
    match socket.get_ref() {
        MaybeTlsStream::Plain(stream) => stream.set_nonblocking(true).context("could not set the socket non-blocking")?,
        MaybeTlsStream::Rustls(stream) => stream
            .sock
            .set_nonblocking(true)
            .context("could not set the TLS socket non-blocking")?,
        _ => return Err(anyhow!("the remote control socket is of an unexpected kind")),
    }

    Ok(())
}

/// Whether an error is "nothing to read yet" rather than a failure.
///
/// `WouldBlock` arrives two ways and both have to be recognised: straight from the socket, and —
/// with rustls in the way — as tungstenite's own `Io` wrapping it after a partial TLS record. Miss
/// either and an idle socket reads as a broken one, which reconnects in a loop.
pub(crate) fn is_would_block(error: &tungstenite::Error) -> bool {
    match error {
        tungstenite::Error::Io(io) => matches!(io.kind(), ErrorKind::WouldBlock | ErrorKind::Interrupted),
        _ => false,
    }
}

/// Queues a message. Does **not** flush.
///
/// `WebSocket::send` would write and flush in one call, and on a non-blocking socket a flush that
/// cannot complete right now returns `WouldBlock` — which is ordinary, not a failure. Reporting it
/// as one tore the control socket down and reconnected, losing the message and the host's
/// reachability along with it. Queue here; [`flush`] is called once per loop iteration and is where
/// the rest of the sending happens.
fn queue(socket: &mut Socket, message: &AgentMessage) -> Result<()> {
    let json = serde_json::to_string(message).context("could not serialise a remote control message")?;
    write_queued(socket, Message::text(json))
}

/// Queues one message on a non-blocking socket without requiring that it leave right now.
///
/// `WebSocket::write` is not the pure "queue it" it reads as. tungstenite formats the frame into its
/// own out-buffer and then, once that buffer holds more than its 128 KiB write threshold, tries the
/// socket — and with rustls in front, *every* write first tries to push the TLS bytes a previous
/// write left pending (`rustls::Stream::complete_prior_io`). On a non-blocking socket either attempt
/// reports `WouldBlock` the moment the kernel's send buffer is full, which a burst of JPEG tiles
/// reaches on a full frame larger than that threshold. The frame is already in the out-buffer by
/// then — nothing is lost, and [`flush`] sends it once the network catches up — so `WouldBlock` here
/// is the same non-event it is there. Treated as fatal it ended the Linux agent's every Wayland
/// session about one second after consent ("IO error: Resource temporarily unavailable"); this
/// agent's `pending_flush` gating made it rarer here, not impossible.
///
/// Generic over the stream so a test can stand in a socket that refuses every write.
pub(crate) fn write_queued<S: Read + Write>(socket: &mut WebSocket<S>, message: Message) -> Result<()> {
    match socket.write(message) {
        Ok(()) => Ok(()),
        Err(err) if is_would_block(&err) => Ok(()),
        Err(err) => Err(anyhow!(err).context("could not queue a remote control message")),
    }
}

/// Pushes whatever is queued. `Ok(false)` means the socket could not take all of it yet, which is
/// not an error — tungstenite keeps the remainder and the next call sends it.
pub(crate) fn flush(socket: &mut Socket) -> Result<bool> {
    match socket.flush() {
        Ok(()) => Ok(true),
        Err(err) if is_would_block(&err) => Ok(false),
        Err(err) => Err(anyhow!(err).context("flushing the remote control socket")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_paste_lets_go_of_held_keys_in_its_turn_not_on_arrival() {
        // ⌘ is down and its C is still queued behind an earlier paste. Releasing on arrival would
        // let go of ⌘ before the C, and the host would get C rather than ⌘C.
        let c_down = ViewerInput::Key { hid: 0x0007_0006, down: true };
        let mut typing = VecDeque::from([Queued::Key(TypedKey::Character('a')), Queued::Input(c_down.clone())]);

        queue_paste(&mut typing, "x");

        assert_eq!(
            Vec::from(typing),
            vec![
                Queued::Key(TypedKey::Character('a')),
                Queued::Input(c_down),
                Queued::Release,
                Queued::Key(TypedKey::Character('x')),
            ]
        );
    }

    fn config_with(api_base_url: &str) -> Config {
        Config { api_base_url: api_base_url.to_string(), fallback_api_base_url: None, api_base_url_from_env: false, enrollment_token: None }
    }

    #[test]
    fn the_control_socket_url_carries_only_the_serial_number() {
        assert_eq!(
            config_with("https://kintsugi.example.com:8443").remote_control_url("C02ABC", None),
            "wss://kintsugi.example.com:8443/api/remote-control?serialNumber=C02ABC"
        );
    }

    #[test]
    fn a_session_socket_url_adds_the_session_id() {
        // Same path, told apart by query string — nginx gates this route on an exact match of one
        // path segment, so a second path would be un-gated.
        assert_eq!(
            config_with("https://kintsugi.example.com:8443").remote_control_url("C02ABC", Some("abc-123")),
            "wss://kintsugi.example.com:8443/api/remote-control?serialNumber=C02ABC&sessionId=abc-123"
        );
    }

    #[test]
    fn https_becomes_wss_and_http_becomes_ws() {
        // tungstenite refuses an http:// address outright rather than assuming, so this rewrite is
        // required rather than cosmetic.
        assert!(config_with("https://host:8443").remote_control_url("S", None).starts_with("wss://"));
        assert!(config_with("http://host:8080").remote_control_url("S", None).starts_with("ws://"));
    }

    #[test]
    fn a_trailing_slash_does_not_double_up() {
        assert_eq!(
            config_with("https://host:8443/").remote_control_url("S", None),
            "wss://host:8443/api/remote-control?serialNumber=S"
        );
    }

    #[test]
    fn the_consent_timeout_is_shorter_than_the_servers_own() {
        // The dialog must be what gives up, so the answer is a reported TimedOut rather than the
        // server inferring one from silence. The server's value is 90s
        // (RemoteControlDefaults.ConsentTimeout).
        assert!(CONSENT_TIMEOUT < Duration::from_secs(90));
    }

    #[test]
    fn an_active_session_reports_itself_and_clears() {
        let active = ActiveSession::default();
        assert!(!active.is_running());

        let stop = active.begin("session-1");
        assert!(active.is_running());
        assert!(!stop.load(Ordering::SeqCst));

        active.end("session-1");
        assert!(!active.is_running());
    }

    #[test]
    fn stopping_names_the_session_so_a_stale_instruction_cannot_cut_a_newer_one_short() {
        let active = ActiveSession::default();
        let stop = active.begin("session-2");

        active.request_stop("session-1");
        assert!(!stop.load(Ordering::SeqCst));

        active.request_stop("session-2");
        assert!(stop.load(Ordering::SeqCst));
    }

    #[test]
    fn ending_a_session_that_is_not_the_running_one_leaves_it_alone() {
        let active = ActiveSession::default();
        active.begin("session-2");

        active.end("session-1");

        assert!(active.is_running());
    }

    #[test]
    fn every_wait_before_the_session_socket_fits_inside_the_server_s_pairing_window() {
        // The agent must run out of attempts before the server runs out of patience, or its own
        // reason — which names the address and the failure — is replaced by the server's "the other
        // end never connected", which names neither.
        let attempts = SESSION_CONNECT_ATTEMPTS;
        let budget = CONSENT_FLUSH_TIMEOUT
            + SESSION_CONNECT_TIMEOUT * attempts
            + SESSION_CONNECT_RETRY_DELAY * (attempts - 1);

        assert!(budget < SERVER_PAIRING_TIMEOUT, "{budget:?} is not inside {SERVER_PAIRING_TIMEOUT:?}");
    }

    #[test]
    fn a_session_connect_attempt_gives_up_sooner_than_the_control_socket_s() {
        // The control socket retries forever on a backoff, so it can afford to wait; a session
        // socket cannot. Equal timeouts would spend the whole pairing window on one attempt.
        assert!(SESSION_CONNECT_TIMEOUT < CONNECT_TIMEOUT);
    }

    #[test]
    fn would_block_is_told_apart_from_a_real_failure() {
        // An idle socket reading as a broken one is a reconnect loop.
        assert!(is_would_block(&tungstenite::Error::Io(std::io::Error::from(ErrorKind::WouldBlock))));
        assert!(is_would_block(&tungstenite::Error::Io(std::io::Error::from(ErrorKind::Interrupted))));
        assert!(!is_would_block(&tungstenite::Error::Io(std::io::Error::from(ErrorKind::ConnectionReset))));
        assert!(!is_would_block(&tungstenite::Error::ConnectionClosed));
    }

    /// A socket whose kernel send buffer is full: every write reports `WouldBlock` until `accept`
    /// is set, after which it takes everything. Reads never return anything.
    struct SaturatedStream {
        accept: std::rc::Rc<std::cell::Cell<bool>>,
        taken: Vec<u8>,
    }

    impl Read for SaturatedStream {
        fn read(&mut self, _: &mut [u8]) -> std::io::Result<usize> {
            Err(ErrorKind::WouldBlock.into())
        }
    }

    impl Write for SaturatedStream {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            if self.accept.get() {
                self.taken.extend_from_slice(bytes);
                Ok(bytes.len())
            } else {
                Err(ErrorKind::WouldBlock.into())
            }
        }

        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    #[test]
    fn a_tile_burst_the_socket_cannot_take_yet_is_queued_rather_than_fatal() {
        // The shape of the failure that ended every Linux Wayland session on its first frame: enough
        // tile bytes to pass tungstenite's write threshold, into a socket that is not draining.
        let accept = std::rc::Rc::new(std::cell::Cell::new(false));
        let stream = SaturatedStream { accept: accept.clone(), taken: Vec::new() };
        let mut socket = WebSocket::from_raw_socket(stream, tungstenite::protocol::Role::Client, None);

        let tile = vec![0xAB_u8; 64 * 1024];
        for _ in 0..4 {
            write_queued(&mut socket, Message::Binary(tile.clone().into())).expect("WouldBlock is not a failure");
        }
        assert!(socket.get_ref().taken.is_empty(), "nothing can have left while the socket refused every write");

        // The network catches up; the loop's flush step sends what was queued, none of it lost.
        accept.set(true);
        socket.flush().expect("a socket that is draining flushes");
        let sent = &socket.get_ref().taken;
        // Four frames, each a header plus the masked payload.
        assert!(sent.len() >= 4 * tile.len(), "sent {} bytes, expected at least {}", sent.len(), 4 * tile.len());
    }
}
