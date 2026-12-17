const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
let draw, canvas, encoding, tainted = false;
let clears = 0;
const timers = new Map();
const video = {videoWidth:1920, videoHeight:1080, currentSrc:'test-video', currentTime:12,
  seeking:false, readyState:4, clientWidth:960, clientHeight:540, offsetWidth:960, offsetHeight:540,
  clientLeft:0, clientTop:0, getBoundingClientRect:() => ({left:0,top:0,right:960,bottom:540,width:960,height:540})};
const document = {querySelectorAll:selector => selector === 'video' ? [video] : [],
  createElement:() => canvas = {getContext:() => ({drawImage:(...args) => draw=args,
    clearRect:(x,y,w,h) => {assert.deepEqual([x,y,w,h],[0,0,canvas.width,canvas.height]); clears++;}}),
    toDataURL:(...args) => { encoding=args; if (tainted) throw Object.assign(new Error(), {name:'SecurityError'}); return 'data:image/png;base64,AA=='; }}};
const window = {addEventListener() {}, chrome:{webview:{postMessage() {}}}}; window.top = window;
vm.runInNewContext(fs.readFileSync(require.resolve('../assets/bridge.js'),'utf8'), {
  window, document, location:{href:'https://example.test/video',hostname:'example.test'},
  crypto:{randomUUID:() => 'test'}, getComputedStyle:() => ({visibility:'visible',display:'block',opacity:'1',objectFit:'contain',objectPosition:'50% 50%'}),
  innerWidth:960,innerHeight:540,setInterval() {},
  setTimeout(fn,ms) {timers.set(fn,ms);return fn;},clearTimeout(fn) {timers.delete(fn);},addEventListener() {},URL
});
const region = {X:.05,Y:.1,Width:.125,Height:240/1080};
assert.equal(window.guideMate.captureFrame(region).method,'canvas');
assert.equal(canvas.width,160); assert.equal(canvas.height,160);
assert.equal(encoding[0],'image/png');
window.guideMate.captureFrame(region,true);
assert.equal(canvas.width,240); assert.equal(canvas.height,240);
assert.equal(encoding[0],'image/jpeg'); assert.equal(encoding[1],.92);
assert.equal(draw[7],240); assert.equal(draw[8],240);
const cached = canvas;
const identity = window.guideMate.captureFrame(region,true).frameId;
assert.equal(canvas,cached); assert.equal(clears,2);
assert.equal(window.guideMate.captureFrame(region,true,identity).method,'unchanged');
assert.equal(clears,2);
window.guideMate.captureFrame(null,true); assert.equal(canvas.width,1920);
assert.equal(canvas,cached);
const expiry = [...timers].filter(([,delay]) => delay === 1500);
assert.equal(expiry.length,1); expiry[0][0]();
assert.equal(cached.width,0);
window.guideMate.captureFrame(region,true);
assert.notEqual(canvas,cached);
video.seeking = true; assert.equal(window.guideMate.captureFrame(region,true),null); video.seeking = false;
tainted = true; assert.equal(window.guideMate.captureFrame(region,true).method,'preview');
const blocked = canvas;
assert.equal(blocked.width,0);
assert.equal(window.guideMate.captureFrame(region).method,'preview');
video.currentSrc = 'different-video'; tainted = false;
assert.equal(window.guideMate.captureFrame(region,true).method,'canvas');
assert.notEqual(canvas,blocked);
console.log('PASS map frame bridge: preserved detail, legacy arrow size, seeking, cross-origin fallback (offline fixture)');
