// Azure runs the functions in UTC. On a computer in Sydney the tests would not notice a missing time zone.
module.exports = () => {
    process.env.TZ = 'UTC';
};
