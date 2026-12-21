using DWMB_AIO.DWMB.Serialization.ApiObjects;
using RestSharp;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.UserSecrets;
using System.Reflection;
using System.Net;
using System.Text.Json;

namespace DWMB_AIO.DWMB.Serialization
{
    class ApiManager
    {
        //private readonly string CLIENT_VERSION = "DWMBClient/0.11.01";

        // Using AppInfo to get version info
        private readonly string CLIENT_VERSION = $"DWMBClient/{DWMB_AIO.AppInfo.DisplayVersion}";

        private readonly string SERVER_ADDRESS;
        private readonly string MESSAGE_FORWARDING_ENDPOINT = "/api/v1/messaging";
        private readonly string REGISTRATION_ENDPOINT = "/api/v1/register";
        private readonly string DEREGISTRATION_ENDPOINT = "/api/v1/deregister";
        private readonly string TEST_ENDPOINT = "/api/v1/test";
        private readonly string HEARTBEAT_ENDPOINT = "/api/v1/heartbeat";
        public required string Token { get; set; }
        public required string Callsign { get; set; }

        public long DiscordId { get; set; }

        public string? DiscordName { get; set; }
        private RestSharp.RestClient client;
        public bool IsRegistered { get; set; } = false;
        public bool IsCapturing { get; set; } = false;

        /// <summary>
        /// The resolved server base URL this instance talks to (whichever
        /// <see cref="ServerConfig"/> constant/override <see cref="LoadServerAddress"/>
        /// picked). Not a secret — the value is already baked into the compiled
        /// assembly and trivially recoverable from it — so it's safe to surface here
        /// for logging/diagnostics (e.g. confirming a build didn't ship with the
        /// placeholder ServerConfig URL).
        /// </summary>
        public string ServerAddress => SERVER_ADDRESS;

        /// <summary>
        /// Details of the most recent failed <see cref="Register"/> call (HTTP status,
        /// error message, response snippet), for logging. Null when the last call
        /// succeeded or none has been made yet.
        /// </summary>
        public string? LastRegistrationError { get; private set; }

        /// <summary>
        /// Raised (at most once per instance) when the server reports this client's token
        /// is no longer registered — e.g. the user sent `remove` to the bot on Discord, or
        /// the registration expired server-side (issue #36). The argument names what
        /// detected it ("heartbeat" or "forward"). Raised on whichever thread made the
        /// request (heartbeat timer or capture thread), so subscribers must marshal to the
        /// UI thread before touching UI.
        /// </summary>
        public event Action<string>? RemoteDeregistered;

        // 0 until RemoteDeregistered has fired; flipped once via Interlocked so concurrent
        // heartbeat/forward detections can't raise it twice.
        private int remoteDeregisterSignalled;

        /// <summary>
        /// Optional sink for diagnostics from background work (heartbeat failures and
        /// exceptions). This class has no logger of its own and the app is a WinExe, so
        /// Console output is invisible; DWMBClient points this at its file logger.
        /// </summary>
        public Action<string>? DiagnosticLog { get; set; }

        // Whether the previous heartbeat succeeded, so failures are logged once when they
        // start (and once on recovery) instead of every 15 seconds during an outage.
        private bool lastHeartbeatOk = true;

        private void LogDiagnostic(string message)
        {
            try
            {
                DiagnosticLog?.Invoke(message);
            }
            catch
            {
                // Diagnostics must never break the heartbeat or forwarding path.
            }
        }


        [SetsRequiredMembers]
        public ApiManager(string token, string callsign, ServerEnvironment environment = ServerEnvironment.Production)
        {
            this.Token = token;
            this.Callsign = callsign;
            this.IsRegistered = false;
            this.SERVER_ADDRESS = LoadServerAddress(environment);

            // Set up RestSharp client for use by other functions later
            var options = new RestClientOptions(SERVER_ADDRESS)
            {
                UserAgent = CLIENT_VERSION
            };

            client = new RestClient(options);

        }

        /// <summary>
        /// Validates the compiled-in DWMB server base URL for the requested
        /// <paramref name="environment"/> (<see cref="ServerConfig.ServerUrl"/> for
        /// Production, <see cref="ServerConfig.ServerUrlDev"/> for Development). Throws
        /// <see cref="DWMBApiException"/> with an actionable message when it is empty or
        /// not a well-formed absolute http(s) URL, so the caller can surface a friendly
        /// dialog instead of a cryptic crash (issue #5). A bad value here means the build
        /// itself is misconfigured, since the URL is compiled in rather than read from a
        /// file at runtime.
        /// </summary>
        private static string LoadServerAddress(ServerEnvironment environment)
        {
            string constantName = environment == ServerEnvironment.Development
                ? nameof(ServerConfig.ServerUrlDev)
                : nameof(ServerConfig.ServerUrl);

            // Priority: environment variable -> user-secrets / configuration -> compiled constant
            string envKey = environment == ServerEnvironment.Development ? "DWMB_SERVER_URL_DEV" : "DWMB_SERVER_URL";

            // 1) Check OS environment variables first
            string? raw = Environment.GetEnvironmentVariable(envKey);
            string source = "";

            if (!string.IsNullOrWhiteSpace(raw))
            {
                source = "Environment variable";
            }

            // 2) If not set, try IConfiguration with environment variables and user-secrets
            if (string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    var configBuilder = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                        .AddEnvironmentVariables()
                        .AddUserSecrets(System.Reflection.Assembly.GetExecutingAssembly(), optional: true);

                    var config = configBuilder.Build();
                    raw = config[envKey];
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        source = "User-secrets / IConfiguration";
                    }
                }
                catch
                {
                    // If user-secrets package isn't available or something fails, ignore and fallback to compiled constant
                    raw = null;
                }
            }

            // 3) Fallback to compiled-in constant
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = (environment == ServerEnvironment.Development
                    ? ServerConfig.ServerUrlDev
                    : ServerConfig.ServerUrl).Trim();
                source = "Compiled constant";
            }

            // Emit a debug log to indicate which source supplied the server URL (useful during local debugging)
            Debug.WriteLine($"DWMB: Server URL source={source}; value={raw}");

            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new DWMBApiException(
                    $"The DWMB server URL is not configured (ServerConfig.{constantName} is empty). " +
                    "This build was not compiled correctly and no runtime override was provided.");
            }

            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new DWMBApiException(
                    $"The configured DWMB server URL (ServerConfig.{constantName}) is not a valid " +
                    $"absolute http(s) URL (found: '{raw}'). This build was not compiled correctly.");
            }

            // Require HTTPS for real servers so forwarded private/on-frequency message
            // content is not sent in cleartext and cannot be tampered with on-path
            // (issue #7). Plain http is tolerated only for loopback/dev use.
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            {
                throw new DWMBApiException(
                    $"The configured DWMB server URL (ServerConfig.{constantName}) uses an insecure " +
                    $"'http://' URL ('{raw}'). Forwarded messages would travel in cleartext. Use " +
                    "'https://' (plain http is only permitted for localhost).");
            }

            return raw;
        }


        /// <summary>
        /// Registration method to register the client with the DWMB server.
        /// </summary>
        /// <param name="token"></param>
        /// <param name="callsign"></param>
        /// <returns></returns>
        public bool Register(string token, string callsign)
        {

            RestRequest registerRequest = new RestRequest(REGISTRATION_ENDPOINT, Method.Get);
            //client.AddDefaultHeader("User-Agent", CLIENT_VERSION);  //getting duplicates in header.  Removing this one, relying on the one set in the RestClientOptions in the constructor.
            registerRequest.AddParameter("token", token);
            registerRequest.AddParameter("callsign", callsign);
            registerRequest.OnBeforeDeserialization = resp => { resp.ContentType = "application/json"; };
            var response = client.Execute<ServerRegistrationResponse>(registerRequest);
            if (response.IsSuccessful && response.Data != null)
            {
                this.Token = response.Data.Token;
                this.Callsign = response.Data.Callsign;
                this.DiscordId = response.Data.DiscordId;
                this.DiscordName = response.Data.DiscordName;
                if (this.DiscordId == 0)  // why would it be zero?  Discord user not found?
                {
                    this.IsRegistered = false;
                    LastRegistrationError = "Registration succeeded but DiscordId was 0 (Discord user not found/linked).";
                    return false;  // registration failed
                }
                else
                {
                    this.IsRegistered = true;
                    LastRegistrationError = null;
                    // Start sending periodic heartbeats
                    StartHeartbeatTimer();
                    return true; // registration successful
                }
            }
            else
            {
                // Capture enough of the failure to tell "wrong/unreachable server URL"
                // (e.g. the compiled-in ServerConfig placeholder) apart from "server
                // reachable but rejected the request" when this ends up in log.txt.
                string snippet = response.Content ?? string.Empty;
                if (snippet.Length > 300) snippet = snippet.Substring(0, 300) + "...";
                LastRegistrationError =
                    $"Target={SERVER_ADDRESS}{REGISTRATION_ENDPOINT}; HTTP={(int)response.StatusCode} {response.StatusCode}; " +
                    $"ErrorMessage={response.ErrorMessage}; ResponseSnippet={snippet}";
                return false; // registration failed
            }
        }


        /// <summary>
        /// Deregisters the client from the DWMB server.
        /// </summary>
        public bool Deregister(string token)
        {

            string deregister_uri = String.Format(DEREGISTRATION_ENDPOINT + "/{0}", token);
            RestRequest deregisterRequest = new RestRequest(deregister_uri, Method.Delete);

            RestResponse response = client.Execute(deregisterRequest);
            var content = response.Content;

            if (string.Equals("ok", content, StringComparison.OrdinalIgnoreCase))
            {
                this.IsRegistered = false;
                // Stop sending periodic heartbeats when deregistered
                StopHeartbeatTimer();
                return true;
            }
            else if (IsTokenNotRegistered(response))
            {
                // Already gone server-side (removed via the bot, or expired) before the
                // user clicked Deregister — the end state they asked for already holds,
                // so report success rather than "De-registration failed" (issue #36).
                this.IsRegistered = false;
                StopHeartbeatTimer();
                return true;
            }
            else
            {
                //MessageBox.Show(string.Format("Error un deregistration rest request.\n{0}", response.Content));
                return false;
            }

        }

        /// <summary>
        /// This method tests the connection to the DWMB server by sending a GET request to the test endpoint.
        /// </summary>
        /// <returns>bool indicating success of the connection test.</returns>
        /// /// <exception cref="DWMBApiException"></exception>
        public bool TestConnection()
        {
            RestRequest testRequest = new RestRequest(TEST_ENDPOINT, Method.Get);
            // User-Agent is already set once via RestClientOptions in the constructor.
            // Calling AddDefaultHeader here accumulated a duplicate header on every call.
            testRequest.OnBeforeDeserialization = resp => { resp.ContentType = "application/json"; };
            var response = client.Execute(testRequest);
            if (response.IsSuccessful)
            {
                Console.WriteLine(" -- Connection test successful.");
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
		/// Forwards the given FSD message to the DWMB server.
		/// </summary>
		/// <param name="pm">Message to forward.</param>
        public void ForwardMessage(DWMB_AIO.DWMB.FsdObjects.FsdMessage pm)
        {
            // convert timestamp to Unix time
            DateTimeOffset dateTimeOffset = new DateTimeOffset(pm.Timestamp);
            long unixTimestamp = dateTimeOffset.ToUnixTimeMilliseconds();

            /* Sample JSON (after server rewrite):
			   NOTE: currently, the API does not parse beyond the first message.
			{
				"token": 	"Wjve5p45aTojv6yzRr72FKs9K1py8ze2auFbB8g328o",
				"messages":	[
					{
						"timestamp": "2018-05-01 10:40:00 PM",
						"sender": "XX_SUP",
						"receiver": "DAL1107",
						"message": "IMMA SWING ZE MIGHTY BAN-HAMMER MUAHAHAHAHA"
					}
				]
			}
			 */

            Console.Write(" -- Forwarding to {0}...", SERVER_ADDRESS);

            // Build the API request
            var request = new RestRequest(MESSAGE_FORWARDING_ENDPOINT, Method.Post)
            {
                RequestFormat = RestSharp.DataFormat.Json
            };

            // Build the JSON object
            var messagePayload = new Message
            {
                timestamp = unixTimestamp.ToString(),
                sender = pm.Sender,
                receiver = pm.Recipient,
                message = pm.Message,
            };

            /* The API accepts a list of messages, but currently only processes the first in the list*/
            var messageList = new List<Message>
            {
                messagePayload
            };

            //POST was not being sent as JSON format.  So trying to force Json.
            //request.AddBody(new ForwardedMessage
            request.AddJsonBody(new ForwardedMessage
            {
                token = this.Token,
                messages = messageList
            });

            RestResponse response = client.Execute(request);

            var content = response.Content;

            if (response.IsSuccessful)
            {
            }
            else if (IsTokenNotRegistered(response))
            {
                // Registration was removed server-side (bot `remove` / expiry) since the
                // last heartbeat — no need to wait for the next one to notice (issue #36).
                SignalRemoteDeregistration("forward");
                throw new DWMBApiException("[Message forwarding error] Registration no longer exists on the server.");
            }
            else
            {
                throw new DWMBApiException(String.Format("[Message forwarding error] {0}", response.Content));
            }

        }

        public void SendHeartbeat()
        {
            RestRequest heartbeatRequest = new RestRequest(HEARTBEAT_ENDPOINT, Method.Get);
            heartbeatRequest.AddParameter("token", this.Token);
            heartbeatRequest.OnBeforeDeserialization = resp => { resp.ContentType = "application/json"; };
            var response = client.Execute(heartbeatRequest);
            if (response.IsSuccessful)
            {
                if (!lastHeartbeatOk)
                {
                    LogDiagnostic("[HEARTBEAT] Heartbeats succeeding again.");
                }
                lastHeartbeatOk = true;
            }
            else if (IsTokenNotRegistered(response))
            {
                // The server no longer knows this token: the user removed it via the bot,
                // or it expired. Tell the app so it stops capturing (issue #36).
                SignalRemoteDeregistration("heartbeat");
            }
            else
            {
                if (lastHeartbeatOk)
                {
                    LogDiagnostic($"[HEARTBEAT] Heartbeat failed: HTTP {(int)response.StatusCode} {response.StatusCode}; " +
                                  $"ErrorMessage={response.ErrorMessage}. Further failures are not logged until one succeeds.");
                }
                lastHeartbeatOk = false;
            }
        }

        /// <summary>
        /// True only for the server's explicit "token not registered" response: HTTP 404
        /// with a JSON body carrying <c>"registered": false</c>. Deliberately strict so a
        /// misrouted request (e.g. a reverse proxy's HTML 404, or a wrong/placeholder server
        /// URL), a 429 rate limit, or a 5xx can never be mistaken for a deregistration and
        /// tear down a working session.
        /// </summary>
        private static bool IsTokenNotRegistered(RestResponse response)
        {
            if (response.StatusCode != HttpStatusCode.NotFound || string.IsNullOrWhiteSpace(response.Content))
            {
                return false;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(response.Content);
                return doc.RootElement.ValueKind == JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("registered", out JsonElement registered) &&
                       registered.ValueKind == JsonValueKind.False;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// Marks this instance as no longer registered, stops heartbeats, and raises
        /// <see cref="RemoteDeregistered"/> — once only, however many requests detect it.
        /// </summary>
        private void SignalRemoteDeregistration(string detectedVia)
        {
            if (Interlocked.CompareExchange(ref remoteDeregisterSignalled, 1, 0) != 0)
            {
                return;
            }

            this.IsRegistered = false;
            StopHeartbeatTimer();
            RemoteDeregistered?.Invoke(detectedVia);
        }

        // Timer used to periodically send heartbeats while registered
        private Timer? heartbeatTimer;
        // 15 seconds. Besides proving liveness, the heartbeat is how the client learns its
        // registration was removed server-side (bot `remove` / expiry — issue #36), since the
        // server can't push to the client; so this also bounds how long a bot-side `remove`
        // takes to stop the app. The server's own liveness check (ping_clients) is time-based
        // (stale after 1 minute), so a shorter interval here doesn't change when it alerts.
        private readonly int HEARTBEAT_INTERVAL_MS = 15_000;

        private void StartHeartbeatTimer()
        {
            // Ensure any existing timer is stopped first
            StopHeartbeatTimer();

            // Schedule periodic heartbeats. First heartbeat will occur after HEARTBEAT_INTERVAL_MS.
            heartbeatTimer = new Timer(_ =>
            {
                try
                {
                    SendHeartbeat();
                }
                catch (Exception ex)
                {
                    // Includes anything thrown by RemoteDeregistered handlers, which run on
                    // this thread. Console output is invisible in a WinExe, so log to file.
                    LogDiagnostic("[HEARTBEAT-ERROR] " + ex);
                }
            }, null, HEARTBEAT_INTERVAL_MS, HEARTBEAT_INTERVAL_MS);
        }

        /// <summary>
        /// Stops periodic heartbeats without deregistering. Used when capture is paused
        /// so the server stops treating this client as online (issue #9). Heartbeats
        /// resume automatically the next time the client registers.
        /// </summary>
        public void StopHeartbeat() => StopHeartbeatTimer();

        private void StopHeartbeatTimer()
        {
            if (heartbeatTimer != null)
            {
                try
                {
                    heartbeatTimer.Dispose();
                }
                catch { }
                heartbeatTimer = null;
            }
        }
    }
}
