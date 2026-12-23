// The customer lives west of Greenwich. Tests that run in UTC would not notice a date that moves to the day before.
module.exports = () => {
    process.env.TZ = "America/New_York";
};
