import http from "k6/http";
import exec from "k6/execution";
import { SharedArray } from "k6/data";
import { Counter, Trend } from "k6/metrics";

const intents = new SharedArray("single use quotes", () => JSON.parse(open(__ENV.INTENTS)));
const accepted = new Counter("accepted_payments");
const latency = new Trend("authorization_ms", true);
const wallet = new Trend("wallet_ms", true);
const status = new Trend("status_ms", true);
const port = Number(__ENV.API_PORT || 8080);
const api = "http://127.0.0.1:" + port + "/api";
const profile = __ENV.PROFILE || "sustained";
const fixed = (rate, duration) => ({executor: "constant-arrival-rate", rate, duration});
const ramp = stages => ({executor: "ramping-arrival-rate", startRate: 5, stages});
const profiles = {
  smoke: fixed(1, "4s"),
  sustained: fixed(100, "60s"),
  mixed: {...fixed(100, "60s"), timeUnit:"3s"},
  spike: ramp([{duration:"10s",target:5},{duration:"1s",target:150},{duration:"10s",target:150},
    {duration:"1s",target:5},{duration:"30s",target:5}]),
  stress: ramp([25,50,75,100,125,150,5].map(target => ({duration:"10s",target}))),
  soak: fixed(1, "30m"),
};
if (!profiles[profile]) throw Error("Unknown profile");
export const options = {
  scenarios: {payments: {timeUnit:"1s", ...profiles[profile], preAllocatedVUs:profile === "smoke" ? 4 : profile === "soak" ? 8 : 200, maxVUs:250}},
  thresholds: {
    dropped_iterations:["count==0"], http_req_failed:["rate==0"],
    accepted_payments:[({smoke:"count==4", sustained:"count==6000", mixed:"count==2000", soak:"count==1800"})[profile] || "count>0"],
    authorization_ms:["p(95)<500"],
    ...(profile === "mixed" ? {wallet_ms:["p(95)<500"], status_ms:["p(95)<500"]} : {}),
  },
};

export default function () {
  // Some k6 versions schedule one more arrival exactly on the end boundary.
  const targets = {smoke:4, sustained:6000, mixed:2000, soak:1800};
  if (exec.scenario.iterationInTest >= targets[profile]) return;
  const intent = intents[exec.scenario.iterationInTest];
  if (!intent) exec.test.abort("Insufficient fresh intents");
  // A 30-minute run outlives both quote and access-token lifetimes.
  // Acquire these in the normal API path and time authorization separately.
  let token = intent.token;
  let body = intent.body;
  if (profile === "soak") {
    const login = http.post(api + "/auth/login", JSON.stringify(intent.login),
      {headers:{"Content-Type":"application/json"}});
    if (login.status !== 200) return;
    token = login.json("accessToken");
    const quote = http.post(api + "/bills/inquire", JSON.stringify({
      billerCode:"topupnet",serviceCode:"mobile",accountReference:intent.phone,declaredPrincipal:"67.00",
    }), {headers:{Authorization:"Bearer " + token,"Content-Type":"application/json"}});
    if (quote.status !== 200 || Number(quote.json("total")) !== 68.01) return;
    body = {quoteId:quote.json("quoteId"),authorizedTotal:quote.json("total"),currency:"EGP"};
  }
  const headers = {Authorization:"Bearer " + token};
  const result = http.post(api + "/payments", JSON.stringify(body), {
    headers:{...headers, "Content-Type":"application/json", "Idempotency-Key":intent.key},
    responseCallback:http.expectedStatuses(202),
  });
  latency.add(result.timings.duration);
  if (result.status !== 202 || !result.json("reference")) return;
  accepted.add(1);
  if (profile === "mixed") {
    wallet.add(http.get(api + "/wallets/me", {headers}).timings.duration);
    status.add(http.get(api + "/payments/" + result.json("reference"),
      {headers,tags:{name:"payment status"}}).timings.duration);
  }
}
