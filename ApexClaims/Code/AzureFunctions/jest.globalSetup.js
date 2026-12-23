// The functions work with days in UTC. Tests that run in UTC would not notice a date read in local time.
module.exports = () => {
    process.env.TZ = 'Australia/Sydney';
};
