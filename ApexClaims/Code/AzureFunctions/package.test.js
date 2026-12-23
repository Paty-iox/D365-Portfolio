const fs = require('fs');
const path = require('path');
const { main } = require('./package.json');

// From Node.js 20 on, no function of the app runs when the main file is missing
test('a main file named in package.json exists', () => {
    expect(main === undefined || fs.existsSync(path.join(__dirname, main))).toBe(true);
});
